using System.Windows;
using System.Windows.Media;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Observation;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.Controls;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.ViewModels;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class Stage153ServerDetailTests
{
    private static CatalogInstance MakeInstance(string id, string name, int port) =>
        new(id, name, id, "de_mirage", "competitive", port, 12, 128, false, [], false);

    private static InstanceRuntimeSnapshot Snap(string id, InstanceLifecycleState state, string label) =>
        new(id, state, label, label, Guid.NewGuid(), 1, state == InstanceLifecycleState.Ready ? 4321 : null,
            DateTimeOffset.UtcNow, state == InstanceLifecycleState.Ready ? 27115 : null, 12,
            state == InstanceLifecycleState.Ready, false, null);

    [Fact]
    public void Navigation_OpensServerDetailAndReturnsSafely()
    {
        using var vm = new PanelViewModel();
        vm.ShowProfile("p.json",
        [
            MakeInstance("lab-01", "Lab 01", 27115),
            MakeInstance("lab-02", "Lab 02", 27125)
        ]);

        var lab01 = vm.VisibleInstances[0];
        var lab02 = vm.VisibleInstances[1];

        vm.OpenServerDetail(lab01, NavSection.Dashboard);
        Assert.True(vm.IsServerDetailActive);
        Assert.Equal("Voltar ao Dashboard", vm.BackButtonLabel);
        Assert.Equal("Lab 01", vm.ActiveSectionTitle);
        Assert.Equal("Lab 01", lab01.ToString());
        Assert.Same(lab01, vm.Selected);

        var changedProps = new List<string?>();
        vm.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);
        vm.Selected = lab02;
        Assert.Equal("Lab 02", vm.ActiveSectionTitle);
        Assert.Contains(nameof(PanelViewModel.ActiveSectionTitle), changedProps);

        vm.ReturnFromServerDetail();
        Assert.True(vm.IsDashboardActive);

        vm.OpenServerDetail(lab02, NavSection.Servers);
        Assert.Equal("Voltar aos servidores", vm.BackButtonLabel);
        Assert.Equal("Active", vm.ServersNavTag);
        vm.ReturnFromServerDetail();
        Assert.True(vm.IsServersActive);

        var clamped = UiPreferences.ClampToBounds(
            UiPreferences.Default with { ActiveSection = NavSection.ServerDetail },
            new Rect(0, 0, 1920, 1080));
        Assert.Equal(NavSection.Servers, clamped.ActiveSection);
    }

    [Fact]
    public void InstanceViewModel_TracksBoundedCpuRamHistoryWithoutFakingUnknown()
    {
        var inst = new InstanceViewModel(MakeInstance("lab-01", "Lab 01", 27115));
        Assert.Equal("Desconhecido", inst.CpuCompactText);
        Assert.Equal("Desconhecido", inst.MemoryCompactText);

        inst.ApplyLifecycleSnapshot(Snap("lab-01", InstanceLifecycleState.Ready, "Servidor pronto"));
        inst.ApplyObservation(new InstanceObservationSnapshot(
            "lab-01",
            null, ObservationConfidence.Unknown,
            null, ObservationConfidence.Unknown,
            null, ObservationConfidence.Unknown,
            new PlayerCountObservation(null, 12, ObservationConfidence.Unknown, "Desconhecido")));

        Assert.Equal("A medir…", inst.CpuCompactText);
        Assert.Equal("A medir…", inst.MemoryCompactText);
        Assert.Empty(inst.CpuHistory);
        Assert.Empty(inst.RamHistory);

        for (int i = 1; i <= InstanceViewModel.MaxResourceHistorySamples + 10; i++)
        {
            inst.ApplyObservation(new InstanceObservationSnapshot(
                "lab-01",
                TimeSpan.FromSeconds(i * 5), ObservationConfidence.Confirmed,
                i * 0.5, ObservationConfidence.Confirmed,
                2000 + i, ObservationConfidence.Confirmed,
                new PlayerCountObservation(0, 12, ObservationConfidence.Confirmed, "0 / 12"),
                WorkingSetMb: 2300 + i,
                CurrentMap: "de_mirage",
                CurrentMapConfidence: ObservationConfidence.Confirmed,
                RconStatusText: "Disponível"));
        }

        Assert.Equal(InstanceViewModel.MaxResourceHistorySamples, inst.CpuHistory.Count);
        Assert.Equal(InstanceViewModel.MaxResourceHistorySamples, inst.RamHistory.Count);
        Assert.Equal(2050, inst.RamHistory[^1]);

        inst.ApplyLifecycleSnapshot(Snap("lab-01", InstanceLifecycleState.Stopped, "Parado"));
        Assert.Empty(inst.CpuHistory);
        Assert.Empty(inst.RamHistory);
        Assert.Equal("Inativo", inst.CpuCompactText);
    }

    [Fact]
    public void UnifiedConsole_FiltersCommandsResponsesWarningsErrorsAndDetectsReconciledStdioNote()
    {
        using var vm = new PanelViewModel();
        vm.ShowProfile("p.json", [MakeInstance("lab-01", "Lab 01", 27115)]);
        var inst = Assert.Single(vm.VisibleInstances);

        inst.ApplyLifecycleSnapshot(Snap("lab-01", InstanceLifecycleState.Ready, "Ativo (reabertura confirmada)"));
        Assert.True(inst.IsReconciledWithoutStdio);

        var t0 = DateTimeOffset.UtcNow;
        vm.ApplyConsoleSnapshot("lab-01", new ConsoleSnapshot(
        [
            new ConsoleEntry(t0.AddSeconds(1), ConsoleEntryKind.Command, "status"),
            new ConsoleEntry(t0.AddSeconds(2), ConsoleEntryKind.Response, "hostname: Lab 01"),
            new ConsoleEntry(t0.AddSeconds(3), ConsoleEntryKind.Info, "Aviso: timeout parcial"),
            new ConsoleEntry(t0.AddSeconds(4), ConsoleEntryKind.Error, "Falha de ligação")
        ], ["status"], false));

        vm.ApplyLogSnapshot("lab-01", new InstanceLogSnapshot(
        [
            new InstanceLogEntry(t0.AddSeconds(5), false, "Loaded de_mirage"),
            new InstanceLogEntry(t0.AddSeconds(6), true, "Native plugin error")
        ], 0, 0, false));

        Assert.Equal(6, vm.FilteredConsoleLines.Count);

        vm.ConsoleFilterMode = ConsoleFilterMode.Commands;
        Assert.Single(vm.FilteredConsoleLines);
        Assert.Equal("Command", vm.FilteredConsoleLines[0].VisualKind);

        vm.ConsoleFilterMode = ConsoleFilterMode.Errors;
        Assert.Equal(2, vm.FilteredConsoleLines.Count);

        vm.ConsoleFilterMode = ConsoleFilterMode.ProcessLogs;
        Assert.Equal(2, vm.FilteredConsoleLines.Count);

        vm.ConsoleFilterMode = ConsoleFilterMode.All;
        vm.ConsoleQuery = "de_mirage";
        Assert.Single(vm.FilteredConsoleLines);
        Assert.Contains("Loaded de_mirage", vm.FilteredConsoleLines[0].FormattedText);
    }

    [Fact]
    public void PlayersTab_SeparatesHumansAndBotsAndBlocksBotBan()
    {
        using var vm = new PanelViewModel();
        vm.ShowProfile("p.json", [MakeInstance("lab-01", "Lab 01", 27115)]);
        var inst = Assert.Single(vm.VisibleInstances);
        inst.ApplyLifecycleSnapshot(Snap("lab-01", InstanceLifecycleState.Ready, "Servidor pronto"));

        inst.ApplyPlayerQueryResult(new PlayerQueryResult(
        [
            new ConnectedPlayer(1, "Alice", "STEAM_1:0:12345", "05:10", 28, IsBot: false),
            new ConnectedPlayer(2, "Bot Brad", null, "02:00", null, IsBot: true),
            new ConnectedPlayer(3, "Bot Troy", null, "01:40", null, IsBot: true)
        ], true, "status", "3 jogadores"));
        vm.RefreshPlayersFilter();

        Assert.Equal("1", inst.HumanPlayersCountText);
        Assert.Equal("2", inst.BotPlayersCountText);
        Assert.Equal(3, vm.FilteredPlayers.Count);

        vm.PlayerTypeFilter = PlayerTypeFilter.Bots;
        Assert.Equal(2, vm.FilteredPlayers.Count);
        Assert.All(vm.FilteredPlayers, p => Assert.False(p.CanBan));
        Assert.All(vm.FilteredPlayers, p => Assert.True(p.CanKick));

        vm.PlayerTypeFilter = PlayerTypeFilter.Humans;
        var human = Assert.Single(vm.FilteredPlayers);
        Assert.Equal("Alice", human.Name);
        Assert.True(human.CanBan);

        vm.PlayerTypeFilter = PlayerTypeFilter.All;
        vm.PlayerSearchQuery = "12345";
        Assert.Single(vm.FilteredPlayers);
    }

    [Fact]
    public void SettingsPreview_NeverExposesSecretsInArgsOrCustomOptions()
    {
        var inst = new InstanceViewModel(MakeInstance("lab-01", "Lab 01", 27115));
        inst.UpdateSafeConfigPreview("rcon_password \"SecretRcon!\" \nsv_setsteamaccount \"GSLT_SECRET\"\nsv_cheats 0");

        Assert.DoesNotContain("SecretRcon!", inst.SanitizedCustomOptionsText);
        Assert.DoesNotContain("GSLT_SECRET", inst.SanitizedCustomOptionsText);
        Assert.DoesNotContain("SecretRcon!", inst.MaskedLaunchArgumentsText);
    }

    [Fact]
    public void ResourceSparklineControl_InstantiatesEmptyAndWithSamplesOnSta()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    try { _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown }; }
                    catch (InvalidOperationException) { }
                }

                var dict = new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/CS2Servers.Desktop;component/Themes/DesignSystem.xaml", UriKind.Absolute)
                };
                Application.Current!.Resources.MergedDictionaries.Add(dict);

                var spark = new ResourceSparklineControl
                {
                    Title = "CPU",
                    CurrentValueText = "1,2%",
                    MaxScaleHint = 100,
                    Samples = [0.4, 0.8, 1.2, 0.9]
                };
                spark.Measure(new Size(300, 120));
                spark.Arrange(new Rect(0, 0, 300, 120));
                spark.ApplyTemplate();

                spark.Samples = [];
                spark.CurrentValueText = "Inativo";
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            throw new Xunit.Sdk.XunitException($"STA ResourceSparklineControl test failed: {failure}");
    }
}
