using CS2Servers.Core.Catalog;
using CS2Servers.Core.Observation;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.ViewModels;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class PanelViewModelTests
{
    private static string Sample(string suffix) =>
        Path.Combine(AppContext.BaseDirectory, "catalogs", $"instances-{suffix}.json");

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(16)]
    public async Task LocalCatalogShowsOnlyUnobservedInstances(int count)
    {
        using var panel = new PanelViewModel();
        string path = Sample(count.ToString());
        var bytes = await File.ReadAllBytesAsync(path);
        await panel.OpenAsync(path);

        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.False(panel.IsDemo);
        Assert.Equal(path, panel.Source);
        Assert.Equal(count, panel.VisibleInstances.Count);
        Assert.All(panel.VisibleInstances, row => Assert.Equal("Desconhecido", row.Status));
        Assert.Same(panel.VisibleInstances.FirstOrDefault(), panel.Selected);
        if (count == 0)
            Assert.Equal("Catálogo vazio.", panel.Placeholder);
    }

    [Fact]
    public async Task DemoIsBundledAndOpeningTheSameDataManuallyClearsSimulation()
    {
        using var panel = new PanelViewModel();
        await panel.UseDemoAsync();
        Assert.True(panel.IsDemo);
        Assert.Equal("Demonstração", panel.Source);
        Assert.Equal(["Online", "Online", "A iniciar", "Offline"],
            panel.VisibleInstances.Select(row => row.Status));

        panel.Query = "bravo";
        await panel.OpenAsync(Sample("4"));
        Assert.Equal("", panel.Query);
        Assert.Equal(4, panel.VisibleInstances.Count);
        Assert.All(panel.VisibleInstances, row => Assert.Equal("Desconhecido", row.Status));
    }

    [Fact]
    public async Task FilterKeepsSelectedObjectWhileItMatchesAndClearsDetailsWhenEmpty()
    {
        using var panel = new PanelViewModel();
        await panel.UseDemoAsync();
        panel.Selected = panel.VisibleInstances[2];
        var selected = panel.Selected;
        foreach (var term in new[] { "charlie", " demo-03 ", "INFERNO", "" })
        {
            panel.Query = term;
            Assert.Same(selected, panel.Selected);
        }

        panel.Query = "inexistente";
        Assert.Null(panel.Selected);
        Assert.Empty(panel.VisibleInstances);
        Assert.Equal("Sem resultados para a pesquisa.", panel.Placeholder);
        panel.Query = "nuKe";
        Assert.Equal("Sala Delta", panel.Selected?.Data.Name);
        Assert.Equal("1 / 4", panel.Count);
    }

    [Fact]
    public async Task PartialCatalogRetainsDiagnosticsWhenFiltered()
    {
        using var panel = new PanelViewModel();
        await panel.OpenAsync(Sample("partial"));
        Assert.Equal(["sala-A", "sala-C"], panel.VisibleInstances.Select(item => item.Data.Id));
        panel.Query = "Torneio";
        Assert.Equal("sala-C", panel.Selected?.Data.Id);
        Assert.Equal([1, 2], panel.Diagnostics.Select(d => d.EntryIndex));
        Assert.Contains("2 entradas rejeitadas", panel.Notice);

        await panel.UseDemoAsync();
        Assert.Empty(panel.Diagnostics);
        Assert.Empty(panel.Notice);
    }

    [Fact]
    public async Task LatestRequestWinsEvenWhenCancelledReaderReturnsAfterwards()
    {
        var delayed = new TaskCompletionSource<CatalogReadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken firstToken = default;
        using var panel = new PanelViewModel((path, token) =>
        {
            if (path == Sample("1"))
                return InstanceCatalogReader.ReadAsync(path, token);
            firstToken = token;
            return delayed.Task;
        });

        var first = panel.UseDemoAsync();
        Assert.Equal("A carregar o catálogo…", panel.Placeholder);
        await panel.OpenAsync(Sample("1"));
        Assert.True(firstToken.IsCancellationRequested);
        var selected = panel.Selected;
        delayed.SetResult(await InstanceCatalogReader.ReadAsync(Sample("4")));
        await first;

        Assert.Equal(Sample("1"), panel.Source);
        Assert.False(panel.IsDemo);
        Assert.Same(selected, Assert.Single(panel.VisibleInstances));
        Assert.Equal("Desconhecido", panel.Selected?.Status);
    }

    [Theory]
    [InlineData(CatalogReadStatus.ReadError, "Erro de leitura")]
    [InlineData(CatalogReadStatus.FileNotFound, "Ficheiro não encontrado")]
    [InlineData(CatalogReadStatus.InvalidFormat, "Formato inválido")]
    [InlineData(CatalogReadStatus.InvalidJson, "JSON inválido")]
    [InlineData(CatalogReadStatus.AllEntriesRejected, "Nenhuma entrada válida")]
    public async Task FailedLoadClearsOldData(CatalogReadStatus status, string message)
    {
        using var panel = new PanelViewModel((path, token) => path == "falha"
            ? Task.FromResult(new CatalogReadResult(status, [], []))
            : InstanceCatalogReader.ReadAsync(path, token));
        await panel.UseDemoAsync();
        await panel.OpenAsync("falha");

        Assert.Null(panel.Selected);
        Assert.Empty(panel.VisibleInstances);
        Assert.StartsWith(message, panel.Placeholder);
    }

    [Fact]
    public async Task ProfileLifecycleUpdatesOnlyAffectedInstanceAndControlsActionAvailability()
    {
        using var panel = new PanelViewModel();
        var read = await InstanceCatalogReader.ReadAsync(Sample("4"));
        panel.ShowProfile("perfil.json", read.Instances);

        Assert.False(panel.IsDemo);
        Assert.All(panel.VisibleInstances, vm =>
        {
            Assert.True(vm.IsProfileMode);
            Assert.Equal("Parado", vm.Status);
            Assert.True(vm.CanStart);
            Assert.False(vm.CanStop);
            Assert.True(vm.CanRestart);
        });

        var changedProps = new List<(string Id, string Prop)>();
        foreach (var vm in panel.VisibleInstances)
            vm.PropertyChanged += (_, e) => changedProps.Add((vm.Data.Id, e.PropertyName ?? ""));

        var runId = Guid.NewGuid();
        panel.ApplyLifecycleSnapshot(new InstanceRuntimeSnapshot(
            "demo-02", InstanceLifecycleState.Ready, "Servidor pronto", "Servidor pronto (10 vagas confirmadas).",
            runId, 1, 5555, DateTimeOffset.UtcNow, 27102, 10, true, false, null));

        Assert.All(changedProps, c => Assert.Equal("demo-02", c.Id));
        var second = panel.VisibleInstances.Single(x => x.Data.Id == "demo-02");
        Assert.Equal("Servidor pronto", second.Status);
        Assert.Equal(5555, second.ProcessId);
        Assert.False(second.CanStart);
        Assert.True(second.CanStop);
        Assert.True(second.CanRestart);

        panel.ApplyLifecycleSnapshot(new InstanceRuntimeSnapshot(
            "demo-03", InstanceLifecycleState.ExternalConflict, "Conflito externo", "Porta ocupada.",
            null, 0, null, null, null, null, false, false, "Porta ocupada."));
        var third = panel.VisibleInstances.Single(x => x.Data.Id == "demo-03");
        Assert.False(third.CanStart);
        Assert.False(third.CanStop);
        Assert.False(third.CanRestart);
    }

    [Fact]
    public async Task ObservationAndLogsUpdateOnlyAffectedOrSelectedInstance()
    {
        using var panel = new PanelViewModel();
        var read = await InstanceCatalogReader.ReadAsync(Sample("4"));
        panel.ShowProfile("perfil.json", read.Instances);

        var changedProps = new List<string>();
        panel.VisibleInstances[0].PropertyChanged += (_, _) => changedProps.Add("demo-01");
        panel.VisibleInstances[1].PropertyChanged += (_, _) => changedProps.Add("demo-02");

        panel.ApplyObservation(new InstanceObservationSnapshot(
            "demo-02",
            TimeSpan.FromSeconds(65), ObservationConfidence.Confirmed,
            1.5, ObservationConfidence.Confirmed,
            128.4, ObservationConfidence.Confirmed,
            new PlayerCountObservation(3, 12, ObservationConfidence.Estimated, "~3 / 12 (estimado)")));

        Assert.DoesNotContain("demo-01", changedProps);
        Assert.Contains("demo-02", changedProps);
        Assert.Equal("00:01:05 (confirmado)", panel.VisibleInstances[1].UptimeText);
        Assert.Equal($"{1.5:F1}% (confirmado)", panel.VisibleInstances[1].CpuText);
        Assert.Equal($"{128.4:F1} MiB (confirmado)", panel.VisibleInstances[1].MemoryText);
        Assert.Equal("~3 / 12 (estimado)", panel.VisibleInstances[1].PlayersText);

        // Selected is demo-01; logs for demo-02 must not overwrite selected view
        panel.ApplyLogSnapshot("demo-02", new InstanceLogSnapshot([new InstanceLogEntry(DateTimeOffset.UtcNow, false, "other")], 0, 0, false));
        Assert.Empty(panel.VisibleLogs);

        panel.ApplyLogSnapshot("demo-01", new InstanceLogSnapshot([new InstanceLogEntry(DateTimeOffset.UtcNow, false, "hello")], 3, 2, true));
        Assert.Single(panel.VisibleLogs);
        Assert.Contains("Em pausa (+2 novas)", panel.LogStatusText);
        Assert.Contains("3 descartada(s) em rajada", panel.LogStatusText);
    }

    [Fact]
    public async Task ConsoleHistoryNavigationAndInstanceIsolationWorkInPanelViewModel()
    {
        using var panel = new PanelViewModel();
        var read = await InstanceCatalogReader.ReadAsync(Sample("4"));
        panel.ShowProfile("perfil.json", read.Instances, hasPasswordLookup: id => id == "demo-01");

        var first = panel.VisibleInstances[0];
        var second = panel.VisibleInstances[1];
        Assert.Equal("Definida (protegida por DPAPI)", first.PasswordStatusText);
        Assert.Equal("Não definida", second.PasswordStatusText);
        Assert.False(first.IsRconAvailable);

        panel.ApplyLifecycleSnapshot(new InstanceRuntimeSnapshot(
            "demo-01", InstanceLifecycleState.Ready, "Servidor pronto", "Pronto",
            Guid.NewGuid(), 1, 1001, DateTimeOffset.UtcNow, 27101, 10, true, false, null));
        Assert.True(first.IsRconAvailable);
        Assert.False(second.IsRconAvailable);

        // Apply console for demo-02 while demo-01 is selected -> ignored
        panel.ApplyConsoleSnapshot("demo-02", new ConsoleSnapshot(
            [new ConsoleEntry(DateTimeOffset.UtcNow, ConsoleEntryKind.Response, "other")],
            ["other-cmd"], false));
        Assert.Empty(panel.ConsoleEntries);

        // Apply console for demo-01 -> updated and Up/Down history navigation works
        panel.ApplyConsoleSnapshot("demo-01", new ConsoleSnapshot(
            [new ConsoleEntry(DateTimeOffset.UtcNow, ConsoleEntryKind.Command, "status")],
            ["status", "mp_restartgame 1"], false));
        Assert.Single(panel.ConsoleEntries);

        panel.ConsoleCommandInput = "say rascunho";
        Assert.True(panel.NavigateHistoryUp());
        Assert.Equal("mp_restartgame 1", panel.ConsoleCommandInput);
        Assert.True(panel.NavigateHistoryUp());
        Assert.Equal("status", panel.ConsoleCommandInput);
        Assert.True(panel.NavigateHistoryDown());
        Assert.Equal("mp_restartgame 1", panel.ConsoleCommandInput);
        Assert.True(panel.NavigateHistoryDown());
        Assert.Equal("say rascunho", panel.ConsoleCommandInput);
        Assert.False(panel.NavigateHistoryDown());
    }
}
