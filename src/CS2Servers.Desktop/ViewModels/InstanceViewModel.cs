using System.Windows.Media;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Observation;
using CS2Servers.Core.Operations;

namespace CS2Servers.Desktop.ViewModels;

public sealed class InstanceViewModel : ObservableObject
{
    public const int MaxResourceHistorySamples = 40;

    private readonly List<double> cpuHistoryBuffer = [];
    private readonly List<double> ramHistoryBuffer = [];

    public InstanceViewModel(CatalogInstance instance)
    {
        Data = instance;
        playersText = $"Desconhecido (0–{instance.MaxPlayers})";
        localConnectCommand = $"connect 127.0.0.1:{instance.Port}";
        UpdateSafeConfigPreview(null);
    }

    public CatalogInstance Data { get; }

    public override string ToString() => Data.Name;

    private string status = "Desconhecido";
    public string Status
    {
        get => status;
        internal set
        {
            if (Set(ref status, value))
                NotifyCardProperties();
        }
    }

    private InstanceLifecycleState lifecycleState = InstanceLifecycleState.Unknown;
    public InstanceLifecycleState LifecycleState
    {
        get => lifecycleState;
        private set
        {
            if (Set(ref lifecycleState, value))
            {
                Notify(nameof(CanStart));
                Notify(nameof(CanStop));
                Notify(nameof(CanRestart));
                Notify(nameof(IsRconAvailable));
                NotifyCardProperties();
            }
        }
    }

    private string stateMessage = "";
    public string StateMessage
    {
        get => stateMessage;
        private set => Set(ref stateMessage, value);
    }

    private int? processId;
    public int? ProcessId
    {
        get => processId;
        private set
        {
            if (Set(ref processId, value))
                Notify(nameof(PidText));
        }
    }

    public string PidText => processId.HasValue ? $"{processId.Value} (confirmado)" : "Desconhecido";

    private string currentMapText = "Desconhecido";
    public string CurrentMapText
    {
        get => currentMapText;
        private set => Set(ref currentMapText, value);
    }

    public string? ConfirmedMapId { get; private set; }

    private ImageSource? mapArtwork;
    public ImageSource? MapArtwork
    {
        get => mapArtwork;
        internal set => Set(ref mapArtwork, value);
    }

    private string rconStatusText = "Inativo";
    public string RconStatusText
    {
        get => rconStatusText;
        private set => Set(ref rconStatusText, value);
    }

    private bool isProfileMode;
    public bool IsProfileMode
    {
        get => isProfileMode;
        internal set
        {
            if (Set(ref isProfileMode, value))
            {
                Notify(nameof(CanStart));
                Notify(nameof(CanStop));
                Notify(nameof(CanRestart));
                Notify(nameof(IsRconAvailable));
                NotifyCardProperties();
            }
        }
    }

    private TimeSpan? confirmedUptime;
    private int? cardConfirmedSlots;
    private double? confirmedCpu;
    private double? confirmedMemoryMb;

    internal double? ConfirmedCpuPercent => confirmedCpu;
    internal double? ConfirmedMemoryMb => confirmedMemoryMb;
    private double? confirmedWorkingSetMb;
    private bool hasPlayerQueryResult;

    private string uptimeText = "Desconhecido";
    public string UptimeText
    {
        get => uptimeText;
        private set => Set(ref uptimeText, value);
    }

    private string cpuText = "Desconhecido";
    public string CpuText
    {
        get => cpuText;
        private set => Set(ref cpuText, value);
    }

    private string memoryText = "Desconhecido";
    public string MemoryText
    {
        get => memoryText;
        private set => Set(ref memoryText, value);
    }

    private string playersText;
    public string PlayersText
    {
        get => playersText;
        private set => Set(ref playersText, value);
    }

    public int? ConfirmedPlayersCount { get; private set; }

    private string localConnectCommand;
    public string LocalConnectCommand
    {
        get => localConnectCommand;
        private set => Set(ref localConnectCommand, value);
    }

    private string externalDiagnosticSummary = "Não verificado";
    public string ExternalDiagnosticSummary
    {
        get => externalDiagnosticSummary;
        private set => Set(ref externalDiagnosticSummary, value);
    }

    private string externalDiagnosticDetail = "Verificação externa separada da ligação local.";
    public string ExternalDiagnosticDetail
    {
        get => externalDiagnosticDetail;
        private set => Set(ref externalDiagnosticDetail, value);
    }

    private IReadOnlyList<ConnectedPlayer> connectedPlayers = [];
    public IReadOnlyList<ConnectedPlayer> ConnectedPlayers
    {
        get => connectedPlayers;
        private set
        {
            if (Set(ref connectedPlayers, value))
            {
                Notify(nameof(ConfirmedHumanCount));
                Notify(nameof(ConfirmedBotCount));
                Notify(nameof(HumanPlayersCountText));
                Notify(nameof(BotPlayersCountText));
                Notify(nameof(HasConnectedPlayers));
                Notify(nameof(HasNoConnectedPlayers));
            }
        }
    }

    private string playersQueryStatus = "Ainda não consultado.";
    public string PlayersQueryStatus
    {
        get => playersQueryStatus;
        private set => Set(ref playersQueryStatus, value);
    }

    private string passwordStatusText = "Não definida";
    public string PasswordStatusText
    {
        get => passwordStatusText;
        internal set => Set(ref passwordStatusText, value);
    }

    private IReadOnlyList<double> cpuHistory = [];
    public IReadOnlyList<double> CpuHistory
    {
        get => cpuHistory;
        private set => Set(ref cpuHistory, value);
    }

    private IReadOnlyList<double> ramHistory = [];
    public IReadOnlyList<double> RamHistory
    {
        get => ramHistory;
        private set => Set(ref ramHistory, value);
    }

    private bool hasSlotMismatch;
    public bool HasSlotMismatch
    {
        get => hasSlotMismatch;
        private set => Set(ref hasSlotMismatch, value);
    }

    private string runtimeAlertText = "";
    public string RuntimeAlertText
    {
        get => runtimeAlertText;
        private set => Set(ref runtimeAlertText, value);
    }

    private string maskedLaunchArgumentsText = "";
    public string MaskedLaunchArgumentsText
    {
        get => maskedLaunchArgumentsText;
        private set => Set(ref maskedLaunchArgumentsText, value);
    }

    private string sanitizedCustomOptionsText = "Nenhuma opção adicional.";
    public string SanitizedCustomOptionsText
    {
        get => sanitizedCustomOptionsText;
        private set => Set(ref sanitizedCustomOptionsText, value);
    }

    public string AutoStartText => Data.StartAutomatically ? "Sim" : "Não";
    public string ConfigFileName => ServerConfigGenerator.GetConfigFileName(Data.Id);
    public string WorkshopSummary => Data.WorkshopAddonIds.Count == 0
        ? "Nenhum"
        : string.Join(", ", Data.WorkshopAddonIds);

    public bool CanStart => IsProfileMode && LifecycleState is
        InstanceLifecycleState.Unknown or InstanceLifecycleState.Stopped or InstanceLifecycleState.Failed;

    public bool CanStop => IsProfileMode && LifecycleState is
        InstanceLifecycleState.StartRequested or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready;

    public bool CanRestart => IsProfileMode && LifecycleState is
        InstanceLifecycleState.Stopped or InstanceLifecycleState.Failed or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready;

    public bool IsRconAvailable => IsProfileMode && LifecycleState is
        InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready;

    public bool IsOnlineState => IsProfileMode
        ? LifecycleState == InstanceLifecycleState.Ready
        : string.Equals(Status, "Online", StringComparison.Ordinal);

    public bool IsStartingState => IsProfileMode
        ? LifecycleState is InstanceLifecycleState.StartRequested or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Stopping
        : string.Equals(Status, "A iniciar", StringComparison.Ordinal);

    public bool IsAttentionState => IsProfileMode &&
        LifecycleState is InstanceLifecycleState.Failed or InstanceLifecycleState.ExternalConflict;

    public bool IsReconciledWithoutStdio => IsProfileMode &&
        string.Equals(Status, "Ativo (reabertura confirmada)", StringComparison.Ordinal);

    public bool IsConfirmedOffline => IsProfileMode
        ? LifecycleState == InstanceLifecycleState.Stopped
        : string.Equals(Status, "Offline", StringComparison.Ordinal);

    public bool IsCardStateUnknown => !IsOnlineState && !IsStartingState && !IsAttentionState && !IsConfirmedOffline;

    public ShellStatus CardStatus => IsOnlineState ? ShellStatus.Healthy
        : IsStartingState ? ShellStatus.Busy
        : IsAttentionState ? ShellStatus.Failure
        : IsConfirmedOffline ? ShellStatus.Unavailable : ShellStatus.Unknown;

    public string CardStatusLabel => IsOnlineState ? "Online" : IsConfirmedOffline ? "Offline" : Status;
    public string CardStatusDetails => string.IsNullOrWhiteSpace(StateMessage) ? Status : $"{Status}\n{StateMessage}";
    public string CardMapLabel => DisplayMapName;
    public string CardMapDetails => IsCurrentMapConfirmed ? $"Mapa em jogo: {ConfirmedMapId}"
        : $"Mapa configurado: {Data.Map} · Mapa em jogo por confirmar";
    public string CardPortLabel => Data.Port > 0 ? $":{Data.Port}" : "—";
    public string CardUptimeLabel => confirmedUptime.HasValue ? UptimeCompactText : "—";
    public string CardUptimeDetails => $"Tempo ativo: {UptimeCompactText}";

    public string CardPlayersLabel
    {
        get
        {
            string players = IsConfirmedOffline ? "0" : ConfirmedPlayersCount?.ToString() ?? "—";
            int slots = cardConfirmedSlots ?? Data.MaxPlayers;
            return $"{players} / {(slots > 0 ? slots.ToString() : "—")}";
        }
    }

    public string CardPlayersDetails
    {
        get
        {
            string capacity = cardConfirmedSlots.HasValue ? "lotação confirmada" : "lotação configurada";
            return $"Jogadores: {CardPlayersLabel} ({capacity}) · — indica dados por confirmar";
        }
    }

    public double CardOccupancy => CardHasOccupancy
        ? Math.Clamp(100d * ConfirmedPlayersCount!.Value / cardConfirmedSlots!.Value, 0, 100) : 0;

    // A configured maximum is useful for context, but does not confirm the runtime occupancy.
    public bool CardHasOccupancy => (IsOnlineState || IsStartingState) &&
        ConfirmedPlayersCount.HasValue && cardConfirmedSlots > 0;

    public string DisplayMapName => ConfirmedMapId ?? Data.Map;
    public bool IsCurrentMapConfirmed => ConfirmedMapId is not null;

    public string CpuCompactText
    {
        get
        {
            if (confirmedCpu is double cpu)
                return $"{cpu:F1}%";
            if (IsOnlineState || IsStartingState)
                return "A medir…";
            if (IsProfileMode || string.Equals(Status, "Offline", StringComparison.Ordinal))
                return "Inativo";
            return "Desconhecido";
        }
    }

    public string MemoryCompactText
    {
        get
        {
            if (confirmedMemoryMb is double mem)
                return $"{mem:F0} MiB";
            if (IsOnlineState || IsStartingState)
                return "A medir…";
            if (IsProfileMode || string.Equals(Status, "Offline", StringComparison.Ordinal))
                return "Inativo";
            return "Desconhecido";
        }
    }

    public string WorkingSetSubtitleText => confirmedWorkingSetMb is double ws
        ? $"Working Set: {ws:F0} MiB"
        : (IsProfileMode ? "Processo cs2.exe" : "Modo leitura");

    public int? ConfirmedHumanCount => hasPlayerQueryResult ? ConnectedPlayers.Count(p => !p.IsBot) : null;
    public int? ConfirmedBotCount => hasPlayerQueryResult ? ConnectedPlayers.Count(p => p.IsBot) : null;

    public string HumanPlayersCountText => ConfirmedHumanCount.HasValue
        ? ConfirmedHumanCount.Value.ToString()
        : (IsRconAvailable ? "Desconhecido" : "0");

    public string BotPlayersCountText => ConfirmedBotCount.HasValue
        ? ConfirmedBotCount.Value.ToString()
        : (IsRconAvailable ? "Desconhecido" : "0");

    public bool HasConnectedPlayers => ConnectedPlayers.Count > 0;
    public bool HasNoConnectedPlayers => ConnectedPlayers.Count == 0;

    public string PlayersCompactText
    {
        get
        {
            if (IsOnlineState || IsStartingState)
            {
                return ConfirmedPlayersCount.HasValue
                    ? $"{ConfirmedPlayersCount.Value} / {Data.MaxPlayers}"
                    : $"Desconhecido / {Data.MaxPlayers}";
            }

            if (IsProfileMode || string.Equals(Status, "Offline", StringComparison.Ordinal))
                return $"0 / {Data.MaxPlayers}";

            return $"Desconhecido / {Data.MaxPlayers}";
        }
    }

    public bool HasConfirmedOccupancy =>
        (IsOnlineState || IsStartingState) && ConfirmedPlayersCount.HasValue && Data.MaxPlayers > 0;

    public double OccupancyRatio =>
        HasConfirmedOccupancy
            ? Math.Clamp((double)ConfirmedPlayersCount!.Value / Data.MaxPlayers, 0.0, 1.0)
            : 0.0;

    public string UptimeCompactText
    {
        get
        {
            if (confirmedUptime is TimeSpan span)
                return $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}";
            if (IsOnlineState || IsStartingState)
                return "A medir…";
            if (IsProfileMode || string.Equals(Status, "Offline", StringComparison.Ordinal))
                return "Inativo";
            return "Desconhecido";
        }
    }

    public bool ShowStartAction => CanStart;
    public bool ShowStopAction => CanStop;
    public bool ShowRestartAction => IsProfileMode &&
        LifecycleState is InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready;

    public int StatusSortRank => IsOnlineState
        ? 0
        : (IsStartingState ? 1 : (IsAttentionState ? 2 : (IsProfileMode || string.Equals(Status, "Offline", StringComparison.Ordinal) ? 3 : 4)));

    public int PlayersSortValue => ConfirmedPlayersCount ?? -1;

    internal void UpdateSafeConfigPreview(string? customOptions)
    {
        var args = ServerConfigGenerator.BuildLaunchArguments(Data, "[oculto]");
        MaskedLaunchArgumentsText = ServerConfigGenerator.MaskSensitiveArguments(args);

        string safeOpts = string.IsNullOrWhiteSpace(customOptions)
            ? "Nenhuma opção adicional."
            : App.SanitizeDiagnosticText(customOptions.Trim());
        SanitizedCustomOptionsText = safeOpts;
    }

    private void NotifyCardProperties()
    {
        Notify(nameof(IsOnlineState));
        Notify(nameof(IsStartingState));
        Notify(nameof(IsAttentionState));
        Notify(nameof(IsReconciledWithoutStdio));
        Notify(nameof(IsConfirmedOffline));
        Notify(nameof(IsCardStateUnknown));
        Notify(nameof(CardStatus));
        Notify(nameof(CardStatusLabel));
        Notify(nameof(CardStatusDetails));
        Notify(nameof(CardMapLabel));
        Notify(nameof(CardMapDetails));
        Notify(nameof(CardUptimeLabel));
        Notify(nameof(CardUptimeDetails));
        Notify(nameof(CardPlayersLabel));
        Notify(nameof(CardPlayersDetails));
        Notify(nameof(CardHasOccupancy));
        Notify(nameof(CardOccupancy));
        Notify(nameof(DisplayMapName));
        Notify(nameof(IsCurrentMapConfirmed));
        Notify(nameof(CpuCompactText));
        Notify(nameof(MemoryCompactText));
        Notify(nameof(WorkingSetSubtitleText));
        Notify(nameof(HumanPlayersCountText));
        Notify(nameof(BotPlayersCountText));
        Notify(nameof(PlayersCompactText));
        Notify(nameof(HasConfirmedOccupancy));
        Notify(nameof(OccupancyRatio));
        Notify(nameof(UptimeCompactText));
        Notify(nameof(ShowStartAction));
        Notify(nameof(ShowStopAction));
        Notify(nameof(ShowRestartAction));
    }

    public void ApplyLifecycleSnapshot(InstanceRuntimeSnapshot snapshot)
    {
        IsProfileMode = true;
        LifecycleState = snapshot.State;
        Status = snapshot.StatusLabel;
        StateMessage = snapshot.Message;
        ProcessId = snapshot.ProcessId;
        HasSlotMismatch = snapshot.HasSlotMismatch;
        cardConfirmedSlots = snapshot.ConfirmedSlots is > 0 ? snapshot.ConfirmedSlots : null;
        RuntimeAlertText = snapshot.HasSlotMismatch
            ? $"Lotação confirmada ({snapshot.ConfirmedSlots}) difere da configuração ({Data.MaxPlayers})."
            : (snapshot.ErrorMessage ?? "");

        if (!IsRconAvailable)
        {
            ConfirmedMapId = null;
            ConfirmedPlayersCount = null;
            confirmedUptime = null;
            confirmedCpu = null;
            confirmedMemoryMb = null;
            confirmedWorkingSetMb = null;
            hasPlayerQueryResult = false;
            cpuHistoryBuffer.Clear();
            ramHistoryBuffer.Clear();
            CpuHistory = [];
            RamHistory = [];
            ConnectedPlayers = [];
            PlayersQueryStatus = "Instância inativa — sem consulta RCON.";
        }
        NotifyCardProperties();
    }

    public void ApplyPlayerQueryResult(PlayerQueryResult result)
    {
        hasPlayerQueryResult = true;
        ConnectedPlayers = result.Players;
        PlayersQueryStatus = result.Message;
    }

    public void SetPlayersQueryError(string message)
    {
        PlayersQueryStatus = message;
    }

    public void ApplyObservation(InstanceObservationSnapshot obs)
    {
        if (obs.Uptime is TimeSpan span && obs.UptimeConfidence == ObservationConfidence.Confirmed)
        {
            confirmedUptime = span;
            UptimeText = $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00} (confirmado)";
        }
        else
        {
            confirmedUptime = null;
            UptimeText = "Desconhecido";
        }

        if (obs.CpuPercent is double cpu && obs.CpuConfidence == ObservationConfidence.Confirmed)
        {
            confirmedCpu = cpu;
            CpuText = $"{cpu:F1}% (confirmado)";
            AppendBoundedSample(cpuHistoryBuffer, cpu);
            CpuHistory = cpuHistoryBuffer.ToArray();
        }
        else
        {
            confirmedCpu = null;
            CpuText = obs.UptimeConfidence == ObservationConfidence.Confirmed ? "A medir…" : "Desconhecido";
        }

        if (obs.MemoryMb is double mem && obs.MemoryConfidence == ObservationConfidence.Confirmed)
        {
            confirmedMemoryMb = mem;
            confirmedWorkingSetMb = obs.WorkingSetMb;
            MemoryText = obs.WorkingSetMb is double ws
                ? $"{mem:F1} MiB priv. / {ws:F1} MiB WS (confirmado)"
                : $"{mem:F1} MiB (confirmado)";
            AppendBoundedSample(ramHistoryBuffer, mem);
            RamHistory = ramHistoryBuffer.ToArray();
        }
        else
        {
            confirmedMemoryMb = null;
            confirmedWorkingSetMb = null;
            MemoryText = "Desconhecido";
        }

        ConfirmedMapId = obs.CurrentMapConfidence == ObservationConfidence.Confirmed && !string.IsNullOrWhiteSpace(obs.CurrentMap)
            ? obs.CurrentMap
            : null;
        CurrentMapText = ConfirmedMapId is not null
            ? $"{ConfirmedMapId} (confirmado)"
            : "Desconhecido";

        RconStatusText = string.IsNullOrWhiteSpace(obs.RconStatusText)
            ? "Desconhecido"
            : obs.RconStatusText;

        ConfirmedPlayersCount = obs.Players.Confidence == ObservationConfidence.Confirmed
            ? obs.Players.Count
            : null;
        PlayersText = obs.Players.DisplayText;
        NotifyCardProperties();
    }

    private static void AppendBoundedSample(List<double> buffer, double value)
    {
        buffer.Add(value);
        if (buffer.Count > MaxResourceHistorySamples)
            buffer.RemoveRange(0, buffer.Count - MaxResourceHistorySamples);
    }

    public void ApplyLocalConnection(LocalConnectionInfo info)
    {
        LocalConnectCommand = info.ConsoleCommand;
    }

    public void ApplyExternalDiagnostic(ExternalConnectionDiagnostic diag)
    {
        ExternalDiagnosticSummary = diag.Summary;
        ExternalDiagnosticDetail = diag.PublicConsoleCommand is not null
            ? $"{diag.Detail} ({diag.PublicConsoleCommand})"
            : diag.Detail;
    }

    public string Mode => Data.GameMode switch
    {
        "casual" => "Casual",
        "competitive" => "Competitivo",
        "wingman" => "Wingman",
        "deathmatch" => "Deathmatch",
        "retakes" => "Retakes",
        _ => Data.GameMode
    };

    public bool Matches(string term) =>
        Data.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        Data.Id.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        Data.Map.Contains(term, StringComparison.OrdinalIgnoreCase);

    public bool MatchesDashboardQuery(string term) =>
        Matches(term) ||
        Data.Hostname.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        Data.Port.ToString().Contains(term, StringComparison.OrdinalIgnoreCase) ||
        (ConfirmedMapId is not null && ConfirmedMapId.Contains(term, StringComparison.OrdinalIgnoreCase));
}
