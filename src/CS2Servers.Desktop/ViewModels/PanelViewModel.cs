using System.IO;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Observation;
using CS2Servers.Core.Operations;

namespace CS2Servers.Desktop.ViewModels;

public sealed class PanelViewModel : ObservableObject, IDisposable
{
    private readonly Func<string, CancellationToken, Task<CatalogReadResult>> read;
    private CancellationTokenSource? current;
    private readonly Dictionary<string, InstanceViewModel> byId = new(StringComparer.Ordinal);
    private IReadOnlyList<InstanceViewModel> all = [];
    private InstanceViewModel? selected;
    private string query = "";
    private string emptyMessage = "";
    private string logQuery = "";
    private bool isLogsPaused;
    private IReadOnlyList<string> visibleLogs = [];
    private string logStatusText = "Sem mensagens";
    private string managerMetricsText = "";
    private string clipboardNotice = "";

    private string consoleQuery = "";
    private string consoleCommandInput = "";
    private string sayMessageInput = "";
    private bool isRconBusy;
    private IReadOnlyList<ConsoleEntry> consoleEntries = [];
    private IReadOnlyList<string> commandHistory = [];
    private int historyCursor = -1;
    private string draftBeforeHistory = "";
    private IReadOnlyList<string> availableCfgs = [];
    private string selectedCfg = "";
    private string selectedQuickMap = "de_mirage";

    public PanelViewModel() : this((path, token) =>
        Task.Run(() => InstanceCatalogReader.ReadAsync(path, token), token)) { }

    public PanelViewModel(Func<string, CancellationToken, Task<CatalogReadResult>> read) =>
        this.read = read;

    public IReadOnlyList<InstanceViewModel> VisibleInstances { get; private set; } = [];
    public IReadOnlyList<CatalogDiagnostic> Diagnostics { get; private set; } = [];
    public string Source { get; private set; } = "Demonstração";
    public bool IsDemo { get; private set; } = true;
    public string Notice { get; private set; } = "";
    public string Placeholder => all.Count == 0 ? emptyMessage : "Sem resultados para a pesquisa.";
    public string Count => VisibleInstances.Count == all.Count
        ? all.Count.ToString() : $"{VisibleInstances.Count} / {all.Count}";

    public IReadOnlyList<string> QuickMaps { get; } =
    [
        "de_dust2", "de_mirage", "de_inferno", "de_nuke", "de_ancient", "de_anubis", "de_vertigo"
    ];

    public event Action? SelectedChanged;
    public event Action? ConsoleFilterChanged;

    public InstanceViewModel? Selected
    {
        get => selected;
        set
        {
            if (Set(ref selected, value))
            {
                historyCursor = -1;
                draftBeforeHistory = "";
                if (value is not null)
                    SelectedQuickMap = value.Data.Map;
                SelectedChanged?.Invoke();
            }
        }
    }

    public string Query
    {
        get => query;
        set
        {
            if (Set(ref query, value))
                Filter();
        }
    }

    public string LogQuery
    {
        get => logQuery;
        set
        {
            if (Set(ref logQuery, value))
                SelectedChanged?.Invoke();
        }
    }

    public bool IsLogsPaused
    {
        get => isLogsPaused;
        set
        {
            if (Set(ref isLogsPaused, value))
                Notify(nameof(PauseLogsLabel));
        }
    }

    public string PauseLogsLabel => IsLogsPaused ? "Retomar" : "Pausar";

    public IReadOnlyList<string> VisibleLogs
    {
        get => visibleLogs;
        private set => Set(ref visibleLogs, value);
    }

    public string LogStatusText
    {
        get => logStatusText;
        private set => Set(ref logStatusText, value);
    }

    public string ManagerMetricsText
    {
        get => managerMetricsText;
        internal set => Set(ref managerMetricsText, value);
    }

    public string ClipboardNotice
    {
        get => clipboardNotice;
        internal set => Set(ref clipboardNotice, value);
    }

    public string ConsoleQuery
    {
        get => consoleQuery;
        set
        {
            if (Set(ref consoleQuery, value))
                ConsoleFilterChanged?.Invoke();
        }
    }

    public string ConsoleCommandInput
    {
        get => consoleCommandInput;
        set => Set(ref consoleCommandInput, value);
    }

    public string SayMessageInput
    {
        get => sayMessageInput;
        set => Set(ref sayMessageInput, value);
    }

    public bool IsRconBusy
    {
        get => isRconBusy;
        private set => Set(ref isRconBusy, value);
    }

    public IReadOnlyList<ConsoleEntry> ConsoleEntries
    {
        get => consoleEntries;
        private set => Set(ref consoleEntries, value);
    }

    public IReadOnlyList<string> AvailableCfgs
    {
        get => availableCfgs;
        internal set
        {
            if (Set(ref availableCfgs, value))
            {
                if (value.Count > 0 && !value.Contains(selectedCfg, StringComparer.OrdinalIgnoreCase))
                    SelectedCfg = value[0];
            }
        }
    }

    public string SelectedCfg
    {
        get => selectedCfg;
        set => Set(ref selectedCfg, value);
    }

    public string SelectedQuickMap
    {
        get => selectedQuickMap;
        set => Set(ref selectedQuickMap, value);
    }

    public void ApplyConsoleSnapshot(string instanceId, ConsoleSnapshot snap)
    {
        if (Selected?.Data.Id != instanceId) return;
        ConsoleEntries = snap.Entries;
        commandHistory = snap.CommandHistory;
        IsRconBusy = snap.IsBusy;
        if (historyCursor >= commandHistory.Count)
            historyCursor = -1;
    }

    public bool NavigateHistoryUp()
    {
        if (commandHistory.Count == 0) return false;
        if (historyCursor == -1)
        {
            draftBeforeHistory = ConsoleCommandInput;
            historyCursor = commandHistory.Count - 1;
        }
        else if (historyCursor > 0)
        {
            historyCursor--;
        }
        ConsoleCommandInput = commandHistory[historyCursor];
        return true;
    }

    public bool NavigateHistoryDown()
    {
        if (historyCursor == -1) return false;
        if (historyCursor < commandHistory.Count - 1)
        {
            historyCursor++;
            ConsoleCommandInput = commandHistory[historyCursor];
        }
        else
        {
            historyCursor = -1;
            ConsoleCommandInput = draftBeforeHistory;
        }
        return true;
    }

    public void ResetHistoryNavigation()
    {
        historyCursor = -1;
        draftBeforeHistory = "";
    }

    private void Filter()
    {
        var previous = Selected;
        string term = Query.Trim();
        VisibleInstances = term.Length == 0 ? all : all.Where(item => item.Matches(term)).ToArray();
        Notify(nameof(VisibleInstances));
        Notify(nameof(Count));
        Notify(nameof(Placeholder));
        Selected = previous is not null && VisibleInstances.Contains(previous)
            ? previous : VisibleInstances.FirstOrDefault();
    }

    public Task UseDemoAsync() =>
        LoadAsync(Path.Combine(AppContext.BaseDirectory, "Demo", "instances-4.json"), true);

    public Task OpenAsync(string path) => LoadAsync(path, false);

    public void ShowProfile(
        string path,
        IReadOnlyList<CatalogInstance> instances,
        Func<string, InstanceRuntimeSnapshot>? snapshotLookup = null,
        Func<string, InstanceObservationSnapshot>? observationLookup = null,
        Func<int, LocalConnectionInfo>? localConnectionLookup = null,
        Func<string, bool>? hasPasswordLookup = null)
    {
        DisposeCurrent();
        IsDemo = false;
        Source = path;
        Notify(nameof(IsDemo));
        Notify(nameof(Source));
        Present(instances, [], "Perfil vazio. Crie ou importe uma instância.");
        foreach (var item in all)
        {
            item.ApplyLifecycleSnapshot(snapshotLookup?.Invoke(item.Data.Id) ?? InstanceRuntimeSnapshot.Initial(item.Data.Id));
            if (observationLookup is not null)
                item.ApplyObservation(observationLookup(item.Data.Id));
            if (localConnectionLookup is not null)
                item.ApplyLocalConnection(localConnectionLookup(item.Data.Port));
            if (hasPasswordLookup is not null)
                item.PasswordStatusText = hasPasswordLookup(item.Data.Id) ? "Definida (protegida por DPAPI)" : "Não definida";
        }
        SelectedChanged?.Invoke();
    }

    public void ApplyLifecycleSnapshot(InstanceRuntimeSnapshot snapshot)
    {
        if (byId.TryGetValue(snapshot.InstanceId, out var item))
            item.ApplyLifecycleSnapshot(snapshot);
    }

    public void ApplyObservation(InstanceObservationSnapshot observation)
    {
        if (byId.TryGetValue(observation.InstanceId, out var item))
            item.ApplyObservation(observation);
    }

    public void ApplyLogSnapshot(string instanceId, InstanceLogSnapshot logSnapshot)
    {
        if (Selected?.Data.Id != instanceId) return;
        IsLogsPaused = logSnapshot.IsPaused;
        VisibleLogs = logSnapshot.Entries.Select(e => e.Formatted).ToArray();

        var parts = new List<string> { $"{logSnapshot.Entries.Count} linha(s)" };
        if (logSnapshot.IsPaused)
            parts.Add(logSnapshot.PausedHiddenCount > 0 ? $"Em pausa (+{logSnapshot.PausedHiddenCount} novas)" : "Em pausa");
        if (logSnapshot.DroppedCount > 0)
            parts.Add($"{logSnapshot.DroppedCount} descartada(s) em rajada");
        LogStatusText = string.Join(" · ", parts);
    }

    private async Task LoadAsync(string path, bool demo)
    {
        DisposeCurrent();
        var request = current = new CancellationTokenSource();
        var token = request.Token;
        IsDemo = demo;
        Source = demo ? "Demonstração" : path;
        Notify(nameof(IsDemo));
        Notify(nameof(Source));
        query = "";
        Notify(nameof(Query));
        Present([], [], "A carregar o catálogo…");

        CatalogReadResult result;
        try
        {
            result = await read(path, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }

        // Even a reader that completed just before cancellation can resume out of order.
        if (current != request)
            return;

        string message = result.Status switch
        {
            CatalogReadStatus.Empty => "Catálogo vazio.",
            CatalogReadStatus.FileNotFound => "Ficheiro não encontrado.",
            CatalogReadStatus.ReadError => "Erro de leitura. Verifique o acesso ao ficheiro.",
            CatalogReadStatus.InvalidJson => "JSON inválido. Verifique o conteúdo do ficheiro.",
            CatalogReadStatus.InvalidFormat => "Formato inválido. O catálogo deve conter uma lista.",
            CatalogReadStatus.AllEntriesRejected => "Nenhuma entrada válida.",
            _ => ""
        };

        Present(result.Instances, result.Diagnostics, message);
        if (demo && all.Count > 0)
            _ = SimulateAsync(token);
    }

    private void Present(IReadOnlyList<CatalogInstance> instances,
        IReadOnlyList<CatalogDiagnostic> diagnostics, string message)
    {
        Diagnostics = diagnostics;
        int rejected = diagnostics.Select(d => d.EntryIndex).Distinct().Count();
        string summary = rejected == 1 ? "1 entrada rejeitada" : $"{rejected} entradas rejeitadas";
        Notice = rejected == 0 ? "" : instances.Count == 0
            ? summary : $"Catálogo parcialmente válido · {summary}";
        Notify(nameof(Notice));
        Notify(nameof(Diagnostics));

        emptyMessage = message;
        byId.Clear();
        all = instances.Select(data => new InstanceViewModel(data)).ToArray();
        foreach (var item in all)
            byId.Add(item.Data.Id, item);
        Filter();
    }

    private async Task SimulateAsync(CancellationToken token)
    {
        ApplyDemoEvent("demo-01", "Online");
        ApplyDemoEvent("demo-02", "Online");
        ApplyDemoEvent("demo-03", "A iniciar");
        ApplyDemoEvent("demo-04", "Offline");

        (string Id, string Status)[] events =
        [
            ("demo-03", "Online"), ("demo-04", "A iniciar"), ("demo-04", "Online"),
            ("demo-03", "Offline"), ("demo-04", "Offline"), ("demo-03", "A iniciar")
        ];
        try
        {
            for (int i = 0; ; i = (i + 1) % events.Length)
            {
                await Task.Delay(TimeSpan.FromSeconds(6), token);
                token.ThrowIfCancellationRequested();
                ApplyDemoEvent(events[i].Id, events[i].Status);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void ApplyDemoEvent(string id, string status)
    {
        if (byId.TryGetValue(id, out var item))
            item.Status = status;
    }

    private void DisposeCurrent()
    {
        current?.Cancel();
        current?.Dispose();
        current = null;
    }

    public void Dispose() => DisposeCurrent();
}
