using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace CS2Servers.Core.Operations;

public enum ConsoleEntryKind
{
    Command,
    Response,
    Error,
    Info
}

public sealed record ConsoleEntry(
    DateTimeOffset TimestampUtc,
    ConsoleEntryKind Kind,
    string Text)
{
    public string Prefix => Kind switch
    {
        ConsoleEntryKind.Command => "> ",
        ConsoleEntryKind.Error => "[ERRO] ",
        ConsoleEntryKind.Info => "[INFO] ",
        _ => ""
    };

    public string Formatted => $"[{TimestampUtc.LocalDateTime:HH:mm:ss}] {Prefix}{Text}";
}

public sealed record ConsoleSnapshot(
    IReadOnlyList<ConsoleEntry> Entries,
    IReadOnlyList<string> CommandHistory,
    bool IsBusy);

public static partial class RconCommandBuilder
{
    [GeneratedRegex(@"^[a-zA-Z0-9_/-]{1,128}$")]
    private static partial Regex SafeMapRegex();

    [GeneratedRegex(@"^[0-9]{1,20}$")]
    private static partial Regex SafeWorkshopIdRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9_.-]{1,128}\.cfg$", RegexOptions.IgnoreCase)]
    private static partial Regex SafeCfgRegex();

    public static string BuildChangeLevel(string map)
    {
        string trimmed = (map ?? "").Trim();
        if (!SafeMapRegex().IsMatch(trimmed) || trimmed.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("Nome de mapa inválido para changelevel.");
        return $"changelevel {trimmed}";
    }

    public static string BuildChangeMapOrWorkshop(string mapOrWorkshop)
    {
        string trimmed = (mapOrWorkshop ?? "").Trim();
        if (trimmed.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase))
        {
            string id = trimmed["workshop:".Length..].Trim();
            if (!SafeWorkshopIdRegex().IsMatch(id))
                throw new ArgumentException("ID de mapa Workshop inválido (esperado workshop:<id numérico>).");
            return $"host_workshop_map {id}";
        }
        return BuildChangeLevel(trimmed);
    }

    public static string BuildRestartMatch() => "mp_restartgame 1";

    public static string BuildStatus() => "status";

    public static string BuildExecCfg(string cfgFile)
    {
        string trimmed = (cfgFile ?? "").Trim();
        if (!SafeCfgRegex().IsMatch(trimmed) || trimmed.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("Nome de ficheiro CFG inválido.");
        return $"exec {trimmed}";
    }

    public static string BuildSay(string message)
    {
        string clean = (message ?? "").Replace('\r', ' ').Replace('\n', ' ').Replace('\0', ' ').Trim();
        if (clean.Length == 0)
            throw new ArgumentException("Indique a mensagem a enviar.");
        if (clean.Length > 200)
            clean = clean[..200];
        return $"say {clean}";
    }

    public static string BuildKick(ConnectedPlayer player, string? reason = null)
    {
        if (!player.UserId.HasValue)
            throw new InvalidOperationException("O jogador não tem UserID confirmado para kickid.");

        string cleanReason = (reason ?? "").Replace('\r', ' ').Replace('\n', ' ').Replace('\0', ' ').Replace('"', '\'').Trim();
        return cleanReason.Length == 0
            ? $"kickid {player.UserId.Value}"
            : $"kickid {player.UserId.Value} \"{cleanReason}\"";
    }

    public static string BuildBan(ConnectedPlayer player, int minutes)
    {
        if (player.IsBot)
            throw new InvalidOperationException("Não é possível banir um BOT.");
        if (minutes < 0)
            throw new ArgumentOutOfRangeException(nameof(minutes), "A duração do banimento deve ser >= 0.");

        if (player.UserId.HasValue)
            return $"banid {minutes} {player.UserId.Value} kick";
        if (!string.IsNullOrWhiteSpace(player.SteamId))
            return $"banid {minutes} {player.SteamId.Trim()} kick";

        throw new InvalidOperationException("O jogador não tem UserID nem SteamID confirmado para banid.");
    }
}

public sealed class RconBusyException(string message) : InvalidOperationException(message);

public sealed class RconStaleExecutionException(string message) : InvalidOperationException(message);

public sealed class RconService : IDisposable
{
    private sealed class InstanceConsoleSession
    {
        public readonly object Sync = new();
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly Queue<ConsoleEntry> Entries = new();
        public readonly List<string> History = new();
        public int WaitingCount;
        public bool IsBusy;
    }

    private readonly Func<Installation?> resolveInstallation;
    private readonly InstanceLifecycleManager lifecycle;
    private readonly IRconClient rconClient;
    private readonly Func<DateTimeOffset> clock;
    private readonly TimeSpan commandTimeout;
    private readonly int maxConsoleEntries;
    private readonly int maxCommandHistory;
    private readonly Func<string, string?>? resolveServerPassword;
    private readonly ConcurrentDictionary<string, InstanceConsoleSession> sessions = new(StringComparer.Ordinal);
    private bool disposed;

    public event Action<string>? ConsoleUpdated;
    public event Action<string, bool, string, ServerStatusTelemetry?>? RconActivityObserved;

    public RconService(
        Func<Installation?> resolveInstallation,
        InstanceLifecycleManager lifecycle,
        IRconClient? rconClient = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? commandTimeout = null,
        int maxConsoleEntries = 250,
        int maxCommandHistory = 50,
        Func<string, string?>? resolveServerPassword = null)
    {
        this.resolveInstallation = resolveInstallation;
        this.lifecycle = lifecycle;
        this.rconClient = rconClient ?? new SystemRconClient();
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        this.commandTimeout = commandTimeout ?? TimeSpan.FromSeconds(5);
        this.maxConsoleEntries = Math.Max(10, maxConsoleEntries);
        this.maxCommandHistory = Math.Max(5, maxCommandHistory);
        this.resolveServerPassword = resolveServerPassword;
    }

    public ConsoleSnapshot GetConsoleSnapshot(string instanceId, string? searchQuery = null)
    {
        var session = sessions.GetOrAdd(instanceId, _ => new InstanceConsoleSession());
        lock (session.Sync)
        {
            string term = searchQuery?.Trim() ?? "";
            ConsoleEntry[] entries = term.Length == 0
                ? session.Entries.ToArray()
                : session.Entries.Where(e => e.Text.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();

            return new ConsoleSnapshot(entries, session.History.ToArray(), session.IsBusy);
        }
    }

    public void ClearConsole(string instanceId)
    {
        var session = sessions.GetOrAdd(instanceId, _ => new InstanceConsoleSession());
        lock (session.Sync)
            session.Entries.Clear();
        ConsoleUpdated?.Invoke(instanceId);
    }

    public string ExportConsoleText(string instanceId, string? searchQuery = null)
    {
        var snap = GetConsoleSnapshot(instanceId, searchQuery);
        return string.Join(Environment.NewLine, snap.Entries.Select(e => e.Formatted));
    }

    public IReadOnlyList<string> ListAvailableCfgFiles()
    {
        var installation = resolveInstallation();
        if (installation is null) return [];
        string cfgDir = Path.Combine(installation.BaseDirectory, "game", "csgo", "cfg");
        if (!Directory.Exists(cfgDir)) return [];
        try
        {
            return Directory.EnumerateFiles(cfgDir, "*.cfg", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Cast<string>()
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (IOException)
        {
            return [];
        }
    }

    public Task<IReadOnlyList<string>> SendCommandAsync(
        string instanceId,
        int expectedPort,
        string rawCommand,
        CancellationToken cancellationToken = default) =>
        SendInternalAsync(instanceId, expectedPort, rawCommand, recordInConsole: true, TimeSpan.Zero, 0, null, null, cancellationToken);

    public Task<IReadOnlyList<string>> SendQueuedCommandAsync(
        string instanceId,
        int expectedPort,
        string rawCommand,
        TimeSpan queueWaitTimeout,
        int maxQueuedWaiters = 8,
        Guid? expectedRunId = null,
        long? expectedGeneration = null,
        CancellationToken cancellationToken = default) =>
        SendInternalAsync(
            instanceId,
            expectedPort,
            rawCommand,
            recordInConsole: true,
            queueWaitTimeout,
            Math.Max(1, maxQueuedWaiters),
            expectedRunId,
            expectedGeneration,
            cancellationToken);

    public async Task<PlayerQueryResult> QueryPlayersAsync(
        string instanceId,
        int expectedPort,
        CancellationToken cancellationToken = default)
    {
        // Try status_json first for richer SteamID data; fall back to status if unsupported or non-JSON.
        try
        {
            var jsonLines = await SendInternalAsync(instanceId, expectedPort, "status_json", recordInConsole: false, TimeSpan.Zero, 0, null, null, cancellationToken);
            var parsedJson = PlayerStatusParser.Parse(jsonLines);
            if (parsedJson.IsParsed && parsedJson.Format == "status_json")
            {
                AppendEntry(instanceId, ConsoleEntryKind.Info, $"Jogadores atualizados ({parsedJson.Players.Count} confirmado(s) via status_json).");
                return parsedJson;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Only fall back to status when server rejected status_json or returned empty; connection/auth errors abort immediately.
            if (ex is UnauthorizedAccessException or InvalidOperationException)
                throw;
            if (ex.Message.Contains("indisponível", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("Tempo limite", StringComparison.OrdinalIgnoreCase))
                throw;
        }

        var statusLines = await SendInternalAsync(instanceId, expectedPort, "status", recordInConsole: false, TimeSpan.Zero, 0, null, null, cancellationToken);
        var parsedText = PlayerStatusParser.Parse(statusLines);
        AppendEntry(instanceId, parsedText.IsParsed ? ConsoleEntryKind.Info : ConsoleEntryKind.Error, parsedText.Message);
        return parsedText;
    }

    private async Task<IReadOnlyList<string>> SendInternalAsync(
        string instanceId,
        int expectedPort,
        string rawCommand,
        bool recordInConsole,
        TimeSpan queueWaitTimeout,
        int maxQueuedWaiters,
        Guid? expectedRunId,
        long? expectedGeneration,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (string.IsNullOrWhiteSpace(instanceId)) throw new ArgumentException("Instância inválida.");

        string normalized = (rawCommand ?? "").Replace('\r', ' ').Replace('\n', ' ').Replace('\0', ' ').Trim();
        if (normalized.Length == 0)
            throw new ArgumentException("Escreva um comando antes de enviar.");
        if (normalized.Length > 512)
            throw new ArgumentException("O comando excede o limite de 512 caracteres.");
        if (ContainsBlockedCredentialMutation(normalized))
            throw new InvalidOperationException("Alterar rcon_password, sv_password ou sv_setsteamaccount diretamente pela consola não é permitido.");

        if (expectedRunId.HasValue || expectedGeneration.HasValue)
        {
            var (_, preSnap) = ValidateTargetInstance(instanceId, expectedPort);
            if ((expectedRunId.HasValue && preSnap.RunId != expectedRunId.Value)
                || (expectedGeneration.HasValue && preSnap.Generation != expectedGeneration.Value))
            {
                throw new RconStaleExecutionException("A execução do servidor mudou antes do envio RCON; comando obsoleto cancelado.");
            }
        }

        var session = sessions.GetOrAdd(instanceId, _ => new InstanceConsoleSession());
        if (queueWaitTimeout <= TimeSpan.Zero)
        {
            if (!await session.Gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("Já existe um comando RCON em execução para esta instância.");
        }
        else
        {
            lock (session.Sync)
            {
                if (session.WaitingCount >= maxQueuedWaiters)
                    throw new RconBusyException($"Fila de comandos RCON cheia ({maxQueuedWaiters}) para a instância '{instanceId}'.");
                session.WaitingCount++;
            }

            bool acquired;
            try
            {
                acquired = await session.Gate.WaitAsync(queueWaitTimeout, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lock (session.Sync)
                    session.WaitingCount = Math.Max(0, session.WaitingCount - 1);
            }

            if (!acquired)
                throw new RconBusyException($"Tempo limite de espera na fila RCON excedido ({queueWaitTimeout.TotalSeconds:0}s) para a instância '{instanceId}'.");
        }

        try
        {
            lock (session.Sync) session.IsBusy = true;
            ConsoleUpdated?.Invoke(instanceId);

            var (installation, snapshot) = ValidateTargetInstance(instanceId, expectedPort);
            if ((expectedRunId.HasValue && snapshot.RunId != expectedRunId.Value)
                || (expectedGeneration.HasValue && snapshot.Generation != expectedGeneration.Value))
            {
                throw new RconStaleExecutionException("A execução ou Generation do servidor mudou durante a espera na fila RCON; comando obsoleto ignorado.");
            }
            Guid? boundRunId = snapshot.RunId;
            long boundGeneration = snapshot.Generation;
            int? boundPid = snapshot.ProcessId;
            int targetPort = snapshot.ConfirmedPort ?? expectedPort;

            string rconPassword = await ServerConfigGenerator.GetOrCreateRconPasswordAsync(installation.Root, instanceId, cancellationToken);
            string? serverPassword = null;
            try { serverPassword = resolveServerPassword?.Invoke(instanceId); }
            catch { serverPassword = null; }

            // Re-verify identity hasn't changed while reading protected credentials.
            var postReadSnap = lifecycle.GetSnapshot(instanceId);
            if (postReadSnap.RunId != boundRunId || postReadSnap.Generation != boundGeneration ||
                postReadSnap.State is not (InstanceLifecycleState.Ready or InstanceLifecycleState.ProcessCreated))
            {
                throw new InvalidOperationException("A execução da instância mudou antes do envio do comando.");
            }

            string maskedCmd = RedactSecrets(MaskSensitiveCommand(normalized), rconPassword, serverPassword);
            if (recordInConsole)
            {
                RecordCommandHistory(session, maskedCmd);
                AppendEntry(instanceId, ConsoleEntryKind.Command, maskedCmd);
            }

            IReadOnlyList<string> response;
            try
            {
                response = await rconClient.ExecuteAsync("127.0.0.1", targetPort, rconPassword, normalized, commandTimeout, boundPid, cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                string msg = $"Tempo limite esgotado ({commandTimeout.TotalSeconds:0}s) na ligação RCON.";
                AppendEntry(instanceId, ConsoleEntryKind.Error, msg);
                RconActivityObserved?.Invoke(instanceId, false, "Timeout RCON", null);
                throw new IOException(msg);
            }
            catch (UnauthorizedAccessException)
            {
                const string msg = "Autenticação RCON recusada pelo servidor.";
                AppendEntry(instanceId, ConsoleEntryKind.Error, msg);
                RconActivityObserved?.Invoke(instanceId, false, "Falha de autenticação", null);
                throw new UnauthorizedAccessException(msg);
            }
            catch (IOException ex)
            {
                string safeMsg = RedactSecrets(ex.Message, rconPassword, serverPassword);
                AppendEntry(instanceId, ConsoleEntryKind.Error, safeMsg);
                RconActivityObserved?.Invoke(instanceId, false, "Indisponível", null);
                throw new IOException(safeMsg);
            }

            // Ensure instance did not stop/switch runs mid-flight before presenting response.
            var afterSnap = lifecycle.GetSnapshot(instanceId);
            if (afterSnap.RunId != boundRunId || afterSnap.Generation != boundGeneration)
            {
                const string msg = "A instância mudou de execução durante a resposta RCON; resposta descartada.";
                AppendEntry(instanceId, ConsoleEntryKind.Error, msg);
                throw new InvalidOperationException(msg);
            }

            var telemetry = PlayerStatusParser.TryParseServerTelemetry(response);
            RconActivityObserved?.Invoke(instanceId, true, "OK", telemetry);

            if (recordInConsole)
            {
                if (response.Count == 0)
                {
                    AppendEntry(instanceId, ConsoleEntryKind.Info, "(sem texto na resposta)");
                }
                else
                {
                    foreach (string line in response)
                        AppendEntry(instanceId, ConsoleEntryKind.Response, RedactSecrets(line, rconPassword, serverPassword));
                }
            }

            return response.Select(l => RedactSecrets(l, rconPassword, serverPassword)).ToArray();
        }
        finally
        {
            lock (session.Sync) session.IsBusy = false;
            session.Gate.Release();
            ConsoleUpdated?.Invoke(instanceId);
        }
    }

    private (Installation Installation, InstanceRuntimeSnapshot Snapshot) ValidateTargetInstance(string instanceId, int expectedPort)
    {
        var installation = resolveInstallation()
            ?? throw new IOException("Diretório da instalação V2 não configurado.");

        var snapshot = lifecycle.GetSnapshot(instanceId);
        if (snapshot.State == InstanceLifecycleState.ExternalConflict || !snapshot.IsIdentityConfirmed)
            throw new InvalidOperationException("A identidade da instância não está confirmada; envio RCON bloqueado.");

        if (snapshot.State is not (InstanceLifecycleState.Ready or InstanceLifecycleState.ProcessCreated))
            throw new InvalidOperationException("A instância precisa de estar em execução para receber comandos RCON.");

        if (snapshot.ConfirmedPort.HasValue && snapshot.ConfirmedPort.Value != expectedPort)
            throw new InvalidOperationException($"A porta confirmada da instância ({snapshot.ConfirmedPort.Value}) difere da porta esperada ({expectedPort}).");

        return (installation, snapshot);
    }

    private void RecordCommandHistory(InstanceConsoleSession session, string command)
    {
        lock (session.Sync)
        {
            if (session.History.Count == 0 || !string.Equals(session.History[^1], command, StringComparison.Ordinal))
            {
                session.History.Add(command);
                while (session.History.Count > maxCommandHistory)
                    session.History.RemoveAt(0);
            }
        }
    }

    private void AppendEntry(string instanceId, ConsoleEntryKind kind, string text)
    {
        var session = sessions.GetOrAdd(instanceId, _ => new InstanceConsoleSession());
        var entry = new ConsoleEntry(clock(), kind, text);
        lock (session.Sync)
        {
            session.Entries.Enqueue(entry);
            while (session.Entries.Count > maxConsoleEntries)
                session.Entries.Dequeue();
        }
        ConsoleUpdated?.Invoke(instanceId);
    }

    public static bool ContainsBlockedCredentialMutation(string command) =>
        Regex.IsMatch(command, @"(?:^|[;\s])(?:rcon_password|sv_password|sv_setsteamaccount)\b", RegexOptions.IgnoreCase);

    public static string MaskSensitiveCommand(string command) =>
        Regex.Replace(command, @"\b(rcon_password|sv_password|sv_setsteamaccount)\s+\S+", "$1 [oculto]", RegexOptions.IgnoreCase);

    private static string RedactSecrets(string text, string rconSecret, string? serverSecret)
    {
        if (!string.IsNullOrEmpty(rconSecret))
            text = text.Replace(rconSecret, "[oculto]", StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(serverSecret))
            text = text.Replace(serverSecret, "[oculto]", StringComparison.Ordinal);
        return text;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var session in sessions.Values)
            session.Gate.Dispose();
    }
}
