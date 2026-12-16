using System.IO;
using System.IO.Packaging;
using System.Windows;
using System.Windows.Media;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Observation;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.ViewModels;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class Stage15ShellTests
{
    private static CatalogInstance MakeInstance(string id, string name, int port = 27015) =>
        new(id, name, id, "de_mirage", "casual", port, 10, 128, false, [], false);

    [Fact]
    public void UiPreferencesStore_SavesAndLoadsRoundTrip()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"cs2v2_uiprefs_{Guid.NewGuid():N}");
        try
        {
            string filePath = Path.Combine(dir, "ui-preferences.json");
            var store = new UiPreferencesStore(filePath);
            var expected = new UiPreferences(1440, 900, true, true, false, NavSection.Servers);

            store.Save(expected);
            var actual = store.Load();

            Assert.Equal(expected, actual);
            Assert.False(File.Exists(filePath + ".tmp"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void UiPreferencesStore_ReturnsDefaultsOnMissingOrCorruptFile()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"cs2v2_uiprefs_bad_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(dir);
            string filePath = Path.Combine(dir, "ui-preferences.json");
            var store = new UiPreferencesStore(filePath);

            Assert.Equal(UiPreferences.Default, store.Load());

            File.WriteAllText(filePath, "{ invalid json !!!");
            Assert.Equal(UiPreferences.Default, store.Load());
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void UiPreferences_ClampToBoundsEnforcesMinimumAndWorkAreaLimits()
    {
        var workArea = new Rect(0, 0, 1366, 728);

        var tiny = UiPreferences.ClampToBounds(new UiPreferences(300, 200, false, false, true, NavSection.Dashboard), workArea);
        Assert.Equal(800, tiny.Width);
        Assert.Equal(600, tiny.Height);

        var huge = UiPreferences.ClampToBounds(new UiPreferences(4000, 2500, false, false, true, NavSection.Settings), workArea);
        Assert.Equal(1366, huge.Width);
        Assert.Equal(728, huge.Height);

        var invalid = UiPreferences.ClampToBounds(new UiPreferences(double.NaN, double.PositiveInfinity, false, false, true, (NavSection)999), workArea);
        Assert.Equal(UiPreferences.DefaultWidth, invalid.Width);
        Assert.Equal(728, invalid.Height);
        Assert.Equal(NavSection.Dashboard, invalid.ActiveSection);
    }

    [Fact]
    public void PanelViewModel_NavigationSwitchesSectionsAndFlags()
    {
        using var vm = new PanelViewModel();
        Assert.Equal(NavSection.Dashboard, vm.ActiveSection);
        Assert.True(vm.IsDashboardActive);
        Assert.False(vm.IsServersActive);
        Assert.False(vm.IsSettingsActive);
        Assert.Equal("Active", vm.DashboardNavTag);
        Assert.Null(vm.ServersNavTag);

        vm.ActiveSection = NavSection.Servers;
        Assert.False(vm.IsDashboardActive);
        Assert.True(vm.IsServersActive);
        Assert.Equal("Servidores", vm.ActiveSectionTitle);
        Assert.Equal("Active", vm.ServersNavTag);
        Assert.Null(vm.DashboardNavTag);

        vm.ActiveSection = NavSection.Settings;
        Assert.True(vm.IsSettingsActive);
        Assert.Equal("Configurações", vm.ActiveSectionTitle);
        Assert.Equal("Active", vm.SettingsNavTag);
    }

    [Fact]
    public void PanelViewModel_AggregatesRealServerCountsWithoutInventingPlayers()
    {
        using var vm = new PanelViewModel();
        CatalogInstance[] items =
        [
            MakeInstance("lab-01", "Lab 01", 27115),
            MakeInstance("lab-02", "Lab 02", 27125),
            MakeInstance("lab-03", "Lab 03", 27135)
        ];

        vm.ShowProfile("profile.json", items);
        Assert.Equal(3, vm.TotalServersCount);
        Assert.Equal(0, vm.OnlineServersCount);
        Assert.Equal(0, vm.StartingServersCount);
        Assert.Equal(3, vm.OfflineServersCount);
        Assert.Equal("0", vm.PlayersAggregateText);

        vm.ApplyLifecycleSnapshot(new InstanceRuntimeSnapshot(
            "lab-01", InstanceLifecycleState.Ready, "Servidor pronto", "Ativo", Guid.NewGuid(), 1, 1234, DateTimeOffset.UtcNow, 27115, 10, true, false, null));
        vm.ApplyLifecycleSnapshot(new InstanceRuntimeSnapshot(
            "lab-02", InstanceLifecycleState.ProcessCreated, "Processo criado", "A aguardar", Guid.NewGuid(), 1, 5678, DateTimeOffset.UtcNow, 27125, 10, true, false, null));

        Assert.Equal(1, vm.OnlineServersCount);
        Assert.Equal(1, vm.StartingServersCount);
        Assert.Equal(1, vm.OfflineServersCount);
        // Nenhum snapshot confirmado de jogadores ainda -> não inventar 0
        Assert.Equal("Desconhecido", vm.PlayersAggregateText);

        vm.ApplyObservation(new InstanceObservationSnapshot(
            "lab-01",
            TimeSpan.FromMinutes(3), ObservationConfidence.Confirmed,
            1.2, ObservationConfidence.Confirmed,
            2400, ObservationConfidence.Confirmed,
            new PlayerCountObservation(4, 10, ObservationConfidence.Confirmed, "4 / 10"),
            WorkingSetMb: 2500,
            CurrentMap: "de_mirage",
            CurrentMapConfidence: ObservationConfidence.Confirmed,
            RconStatusText: "Disponível"));

        Assert.Equal("4 (+?)", vm.PlayersAggregateText);

        vm.ApplyObservation(new InstanceObservationSnapshot(
            "lab-02",
            TimeSpan.FromMinutes(1), ObservationConfidence.Confirmed,
            0.8, ObservationConfidence.Confirmed,
            2100, ObservationConfidence.Confirmed,
            new PlayerCountObservation(2, 10, ObservationConfidence.Confirmed, "2 / 10"),
            WorkingSetMb: 2200,
            CurrentMap: "de_dust2",
            CurrentMapConfidence: ObservationConfidence.Confirmed,
            RconStatusText: "Disponível"));

        Assert.Equal("6", vm.PlayersAggregateText);
    }

    [Fact]
    public void PanelViewModel_RecentActivitiesIsCappedToEightEntries()
    {
        using var vm = new PanelViewModel();
        Assert.True(vm.HasNoRecentActivities);

        for (int i = 1; i <= 12; i++)
            vm.AddActivity($"Evento {i}");

        Assert.False(vm.HasNoRecentActivities);
        Assert.Equal(8, vm.RecentActivities.Count);
        Assert.Contains("Evento 12", vm.RecentActivities[0]);
        Assert.Contains("Evento 5", vm.RecentActivities[7]);
    }

    [Fact]
    public void DesignSystem_ProvidesExactFrozenPaletteTokensAndLegacyAliases()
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

                (string Key, string Hex)[] expectedBrushes =
                [
                    ("BgPrimary", "#FF0B1018"),
                    ("BgSidebar", "#FF101722"),
                    ("BgCard", "#FF141E2C"),
                    ("BorderDefault", "#FF263344"),
                    ("AccentPrimary", "#FF5EEAD4"),
                    ("TextPrimary", "#FFF1F5F9"),
                    ("TextSecondary", "#FF94A3B8"),
                    ("StatusSuccess", "#FF34D399"),
                    ("StatusError", "#FFF87171"),
                    ("StatusWarning", "#FFFBBF24"),
                    ("Surface", "#FF141E2C"),
                    ("Line", "#FF263344"),
                    ("Muted", "#FF94A3B8"),
                    ("Accent", "#FF5EEAD4")
                ];

                foreach (var (key, hex) in expectedBrushes)
                {
                    Assert.True(dict.Contains(key), $"Missing brush token: {key}");
                    var brush = Assert.IsType<SolidColorBrush>(dict[key]);
                    Assert.True(brush.IsFrozen, $"Brush '{key}' should be frozen for performance.");
                    Assert.Equal(hex, brush.Color.ToString());
                }

                string[] compatibilityResources =
                [
                    "Icon", "FieldLabel", "FieldValue", "InstanceItem", "InstanceTabItem", "Status", "StatusLabel",
                    "PrimaryButton", "DangerButton", "GhostButton", "SidebarNavButton", "CardBorder", "StatusPillBorder"
                ];

                foreach (var key in compatibilityResources)
                    Assert.True(dict.Contains(key), $"Missing style/template resource: {key}");

                Application.Current!.Resources.MergedDictionaries.Add(dict);
                var controlsToInstantiate = new FrameworkElement[]
                {
                    new System.Windows.Controls.Button { Content = "Default" },
                    new System.Windows.Controls.Button { Content = "Primary", Style = (Style)dict["PrimaryButton"] },
                    new System.Windows.Controls.Button { Content = "Danger", Style = (Style)dict["DangerButton"] },
                    new System.Windows.Controls.Button { Content = "Ghost", Style = (Style)dict["GhostButton"] },
                    new System.Windows.Controls.Button { Content = "Sidebar", Style = (Style)dict["SidebarNavButton"], Tag = "Active" },
                    new System.Windows.Controls.Button { Content = "Toggle", Style = (Style)dict["IconToggleButton"] },
                    new System.Windows.Controls.TextBox { Text = "test" },
                    new System.Windows.Controls.PasswordBox(),
                    new System.Windows.Controls.ComboBox(),
                    new System.Windows.Controls.CheckBox { IsChecked = true },
                    new System.Windows.Controls.TabItem { Header = "Tab", Style = (Style)dict["InstanceTabItem"] },
                    new System.Windows.Controls.ListBoxItem { Style = (Style)dict["InstanceItem"] },
                    new System.Windows.Controls.Border { Style = (Style)dict["CardBorder"] },
                    new System.Windows.Controls.Border { Style = (Style)dict["StatusPillBorder"] }
                };

                foreach (var ctrl in controlsToInstantiate)
                {
                    ctrl.ApplyTemplate();
                    Assert.NotNull(ctrl);
                }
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
            throw new Xunit.Sdk.XunitException($"STA DesignSystem validation failed: {failure}");
    }
}
