using CS2Servers.Core.Catalog;
using CS2Servers.Core.Observation;
using CS2Servers.Core.Operations;

namespace CS2Servers.Desktop.ViewModels;

public sealed class InstanceViewModel(CatalogInstance instance) : ObservableObject
{
    public CatalogInstance Data { get; } = instance;

    private string status = "Desconhecido";
    public string Status
    {
        get => status;
        internal set => Set(ref status, value);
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
            }
        }
    }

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

    private string playersText = $"Desconhecido (0–{instance.MaxPlayers})";
    public string PlayersText
    {
        get => playersText;
        private set => Set(ref playersText, value);
    }

    private string localConnectCommand = $"connect 127.0.0.1:{instance.Port}";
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
        private set => Set(ref connectedPlayers, value);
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

    public string AutoStartText => Data.StartAutomatically ? "Sim" : "Não";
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

    public void ApplyLifecycleSnapshot(InstanceRuntimeSnapshot snapshot)
    {
        IsProfileMode = true;
        LifecycleState = snapshot.State;
        Status = snapshot.StatusLabel;
        StateMessage = snapshot.Message;
        ProcessId = snapshot.ProcessId;
        if (!IsRconAvailable)
        {
            ConfirmedMapId = null;
            ConnectedPlayers = [];
            PlayersQueryStatus = "Instância inativa — sem consulta RCON.";
        }
    }

    public void ApplyPlayerQueryResult(PlayerQueryResult result)
    {
        ConnectedPlayers = result.Players;
        PlayersQueryStatus = result.Message;
    }

    public void SetPlayersQueryError(string message)
    {
        PlayersQueryStatus = message;
    }

    public void ApplyObservation(InstanceObservationSnapshot obs)
    {
        UptimeText = obs.Uptime is TimeSpan span && obs.UptimeConfidence == ObservationConfidence.Confirmed
            ? $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00} (confirmado)"
            : "Desconhecido";

        CpuText = obs.CpuPercent is double cpu && obs.CpuConfidence == ObservationConfidence.Confirmed
            ? $"{cpu:F1}% (confirmado)"
            : (obs.UptimeConfidence == ObservationConfidence.Confirmed ? "A medir…" : "Desconhecido");

        MemoryText = obs.MemoryMb is double mem && obs.MemoryConfidence == ObservationConfidence.Confirmed
            ? (obs.WorkingSetMb is double ws
                ? $"{mem:F1} MiB priv. / {ws:F1} MiB WS (confirmado)"
                : $"{mem:F1} MiB (confirmado)")
            : "Desconhecido";

        ConfirmedMapId = obs.CurrentMapConfidence == ObservationConfidence.Confirmed && !string.IsNullOrWhiteSpace(obs.CurrentMap)
            ? obs.CurrentMap
            : null;
        CurrentMapText = ConfirmedMapId is not null
            ? $"{ConfirmedMapId} (confirmado)"
            : "Desconhecido";

        RconStatusText = string.IsNullOrWhiteSpace(obs.RconStatusText)
            ? "Desconhecido"
            : obs.RconStatusText;

        PlayersText = obs.Players.DisplayText;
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

    internal bool Matches(string term) =>
        Data.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        Data.Id.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        Data.Map.Contains(term, StringComparison.OrdinalIgnoreCase);
}
