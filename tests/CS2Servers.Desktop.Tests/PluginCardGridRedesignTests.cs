using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.Controls;
using CS2Servers.Desktop.ViewModels;
using CS2Servers.Desktop.Views;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class PluginCardGridRedesignTests
{
    private static void RunSta(Action body)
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

                bool hasDesignSystem = Application.Current!.Resources.MergedDictionaries
                    .Any(d => d.Source?.OriginalString.Contains("DesignSystem.xaml", StringComparison.OrdinalIgnoreCase) == true);
                if (!hasDesignSystem)
                {
                    Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/CS2Servers.Desktop;component/Themes/DesignSystem.xaml", UriKind.Absolute)
                    });
                }

                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                body();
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
            throw new Xunit.Sdk.XunitException($"STA PluginCardGridRedesignTests failed: {failure}");
    }

    private static T PumpTask<T>(Task<T> task)
    {
        var frame = new DispatcherFrame();
        task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        return task.GetAwaiter().GetResult();
    }

    private static void PumpTask(Task task)
    {
        var frame = new DispatcherFrame();
        task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static FrameworkStatus MakeFramework(FrameworkKind kind, bool installed = true, string? available = null, ExtensionCheckOutcome outcome = ExtensionCheckOutcome.NotChecked)
    {
        string name = kind switch
        {
            FrameworkKind.MetamodSource => "Metamod:Source",
            FrameworkKind.CounterStrikeSharp => "CounterStrikeSharp",
            _ => "CS2Fixes (Opcional)"
        };
        return new FrameworkStatus(
            kind,
            name,
            "https://github.com/example/" + kind,
            "example/" + kind,
            installed,
            installed ? "1.0.0" : null,
            available,
            18,
            18,
            kind == FrameworkKind.MetamodSource ? [] : ["Metamod:Source"],
            true,
            false,
            installed ? "Instalado" : "Não instalado",
            @"C:\fake\" + kind,
            CheckOutcome: outcome,
            CheckErrorMessage: outcome == ExtensionCheckOutcome.Failed ? "Timeout HTTP" : null,
            LastCheckedAtUtc: outcome == ExtensionCheckOutcome.NotChecked ? null : DateTimeOffset.UtcNow);
    }

    private static InstalledPluginInfo MakePlugin(
        string name,
        PluginScopeKind scope,
        string? targetInstanceId = null,
        string version = "1.0.0",
        string? latest = null,
        ExtensionCheckOutcome outcome = ExtensionCheckOutcome.NotChecked,
        bool quarantined = false) =>
        new(
            scope == PluginScopeKind.PerInstance && !string.IsNullOrWhiteSpace(targetInstanceId)
                ? $"css:{name.ToLowerInvariant()}@{targetInstanceId.ToLowerInvariant()}"
                : $"css:{name.ToLowerInvariant()}",
            name,
            "CounterStrikeSharp",
            version,
            "DevTeam",
            "Plugin desc",
            ["CounterStrikeSharp"],
            PluginSourceKind.GitHubRelease,
            $"dev/{name}",
            true,
            $@"C:\fake\{name}",
            false,
            null,
            PluginServerLoadState.Unknown,
            "RCON não verificado",
            GitHubRepository: $"dev/{name}",
            InstalledRelease: version,
            LatestAvailableVersion: latest,
            LastCheckedUtc: outcome == ExtensionCheckOutcome.NotChecked ? null : DateTimeOffset.UtcNow,
            CheckOutcome: outcome,
            CheckErrorMessage: outcome == ExtensionCheckOutcome.Failed ? "Erro GitHub 502" : null,
            IsQuarantined: quarantined,
            QuarantineReason: quarantined ? "Falha no arranque" : null,
            Scope: scope,
            TargetInstanceId: targetInstanceId);

    [Fact]
    public void CardGrid_HandlesZeroOneThreeAndManyComponents_AndLongNames()
    {
        RunSta(() =>
        {
            using var vm = new PanelViewModel();
            using var view = new ExtensionsView(vm, () => null, null, () => new HttpClient(new StubHandler()), () => false, null, () => { });
            var list = Assert.IsType<ListBox>(view.FindName("ComponentsList"));
            var empty = Assert.IsType<Border>(view.FindName("EmptyStatePanel"));

            // 0 components
            view.LoadSnapshotForPresentation([], []);
            Assert.Empty(list.Items);
            Assert.Equal(Visibility.Visible, empty.Visibility);
            Assert.Equal(Visibility.Collapsed, list.Visibility);

            // 1 component
            view.LoadSnapshotForPresentation([MakeFramework(FrameworkKind.MetamodSource)], []);
            Assert.Single(list.Items);
            Assert.Equal(Visibility.Visible, list.Visibility);
            Assert.Equal(Visibility.Collapsed, empty.Visibility);
            var single = Assert.IsType<ExtensionComponentItem>(list.Items[0]);
            Assert.Equal("Base partilhada", single.ScopeBadgeText);
            Assert.Equal("Detalhes", single.CardPrimaryActionLabel);

            // 3 components (2 frameworks + 1 legacy plugin)
            view.LoadSnapshotForPresentation(
                [MakeFramework(FrameworkKind.MetamodSource), MakeFramework(FrameworkKind.CounterStrikeSharp)],
                [MakePlugin("Brics", PluginScopeKind.LegacyShared, version: "2.4.8", latest: "2.4.8", outcome: ExtensionCheckOutcome.UpToDate)]);
            Assert.Equal(3, list.Items.Count);
            var brics = list.Items.Cast<ExtensionComponentItem>().Single(i => i.Name == "Brics");
            Assert.Equal("Legado (por migrar)", brics.ScopeBadgeText);
            Assert.Equal("Configurar", brics.CardPrimaryActionLabel);
            Assert.True(brics.HasLastCheckedTime);
            Assert.StartsWith("Verificado:", brics.CardLastCheckedText);

            // 24 components including very long name, failure, quarantine, update, Global, PerInstance(2)
            var manyPlugins = new List<InstalledPluginInfo>
            {
                MakePlugin("SuperUltraMegaLongPluginNameThatShouldTrimGracefullyWithoutOverflowingCardLayout", PluginScopeKind.Global, version: "1.2.3", latest: "2.0.0", outcome: ExtensionCheckOutcome.UpdateAvailable),
                MakePlugin("FailCheckPlugin", PluginScopeKind.Global, outcome: ExtensionCheckOutcome.Failed),
                MakePlugin("QuarantinedPlugin", PluginScopeKind.Global, quarantined: true),
                MakePlugin("SharedPerInstMod", PluginScopeKind.PerInstance, "lab-01", version: "1.0.0", outcome: ExtensionCheckOutcome.UpToDate, latest: "1.0.0"),
                MakePlugin("SharedPerInstMod", PluginScopeKind.PerInstance, "lab-02", version: "1.1.0", outcome: ExtensionCheckOutcome.Failed)
            };
            for (int i = 1; i <= 17; i++)
                manyPlugins.Add(MakePlugin($"Mod{i:D2}", i % 2 == 0 ? PluginScopeKind.Global : PluginScopeKind.PerInstance, i % 2 == 0 ? null : $"srv-{i}"));

            view.LoadSnapshotForPresentation(
                [MakeFramework(FrameworkKind.MetamodSource), MakeFramework(FrameworkKind.CounterStrikeSharp)],
                manyPlugins);

            // 2 frameworks + 1 grouped SharedPerInstMod + 3 special + 17 = 23 cards
            Assert.Equal(23, list.Items.Count);

            var grouped = list.Items.Cast<ExtensionComponentItem>().Single(i => i.Name == "SharedPerInstMod");
            Assert.Equal("Por instância (2)", grouped.ScopeBadgeText);
            Assert.Equal(2, grouped.AssignedInstanceCount);
            Assert.True(grouped.HasMultipleAssignedInstances);
            Assert.Equal("v1.0.0 (+1)", grouped.InstalledVersion);
            Assert.True(grouped.HasFailure);
            Assert.Contains("[lab-02]", grouped.ErrorOrWarningText);
            Assert.DoesNotContain("[lab-01]", grouped.ErrorOrWarningText);

            var longCard = list.Items.Cast<ExtensionComponentItem>().Single(i => i.Name.StartsWith("SuperUltra", StringComparison.Ordinal));
            Assert.True(longCard.ShowCardUpdateBadge);
            Assert.Equal("Atualização: v2.0.0", longCard.CardUpdateText);
            Assert.Equal("Configurar", longCard.CardPrimaryActionLabel);

            view.ApplyResponsiveLayout(1366, 768);
            view.Measure(new Size(1366, 768));
            view.Arrange(new Rect(0, 0, 1366, 768));
            view.UpdateLayout();
        });
    }

    [Theory]
    [InlineData(1366, 3)]  // 1366×768 @ 100%
    [InlineData(1093, 3)]  // 1366×768 @ 125%
    [InlineData(911, 2)]   // 1366×768 @ 150%
    [InlineData(800, 2)]   // 800×600 @ 100%
    [InlineData(640, 2)]   // 800×600 @ 125%
    [InlineData(533, 1)]   // 800×600 @ 150%
    public void CardGridColumns_MatchResponsiveBreakpoints(double width, int expectedColumns)
    {
        Assert.Equal(expectedColumns, ExtensionsView.CalculateCardGridColumns(width));
    }

    [Fact]
    public void DetailsDialog_FrameworkHidesScope_AndPluginShowsOnlyRealDiscoveredConfigs()
    {
        RunSta(() =>
        {
            var mmItem = new ExtensionComponentItem(MakeFramework(FrameworkKind.MetamodSource));
            var fwDlg = new ExtensionDetailsDialog(null, mmItem);
            Assert.Equal("Detalhes · Metamod:Source", fwDlg.Title);
            Assert.Equal(Visibility.Collapsed, ((FrameworkElement)fwDlg.DetailPanel.FindName("ScopeSection")).Visibility);
            Assert.Equal("Base partilhada", ((TextBlock)fwDlg.DetailPanel.FindName("ScopeBadgeText")).Text);
            Assert.Equal(Visibility.Collapsed, ((FrameworkElement)fwDlg.DetailPanel.FindName("ConfigureBtn")).Visibility);
            fwDlg.Close();

            var pluginNoCfg = new ExtensionComponentItem(MakePlugin("NoCfgMod", PluginScopeKind.Global));
            var opts = new[]
            {
                new ScopeInstanceOption("lab-01", "Lab 01", IsActive: true, IsCurrentlyAssigned: false),
                new ScopeInstanceOption("lab-02", "Lab 02", IsActive: false, IsCurrentlyAssigned: false)
            };
            var pNoCfgDlg = new ExtensionDetailsDialog(null, pluginNoCfg, false, opts, [MakeFramework(FrameworkKind.MetamodSource), MakeFramework(FrameworkKind.CounterStrikeSharp)], []);
            Assert.Equal("Configurar · NoCfgMod", pNoCfgDlg.Title);
            Assert.Equal(Visibility.Visible, ((FrameworkElement)pNoCfgDlg.DetailPanel.FindName("ScopeSection")).Visibility);
            Assert.Equal(Visibility.Visible, ((FrameworkElement)pNoCfgDlg.DetailPanel.FindName("ConfigEmptyText")).Visibility);
            Assert.Equal(Visibility.Collapsed, ((FrameworkElement)pNoCfgDlg.DetailPanel.FindName("DiscoveredConfigsList")).Visibility);
            Assert.Equal(Visibility.Collapsed, ((FrameworkElement)pNoCfgDlg.DetailPanel.FindName("ConfigureBtn")).Visibility);
            // Switching to PerInstance shows restart impact when lab-01 is selected
            ((RadioButton)pNoCfgDlg.DetailPanel.FindName("ScopePerInstanceRadio")).IsChecked = true;
            var instPanel = (StackPanel)pNoCfgDlg.DetailPanel.FindName("ScopeInstancesPanel");
            var cbLab01 = instPanel.Children.OfType<CheckBox>().First();
            cbLab01.IsChecked = true;
            string impact = ((TextBlock)pNoCfgDlg.DetailPanel.FindName("ScopeImpactText")).Text;
            Assert.Contains("lab-01", impact);
            pNoCfgDlg.Close();

            var discovered = new[]
            {
                new PluginConfigFileInfo(@"C:\fake\cfg\CfgMod.json", "[lab-01] plugins/CfgMod/CfgMod.json", PluginConfigFormat.Json, false, PluginScopeKind.PerInstance, "lab-01")
            };
            var pCfgItem = new ExtensionComponentItem(MakePlugin("CfgMod", PluginScopeKind.PerInstance, "lab-01"));
            var pCfgDlg = new ExtensionDetailsDialog(null, pCfgItem, false, opts, [], discovered);
            Assert.Equal(Visibility.Collapsed, ((FrameworkElement)pCfgDlg.DetailPanel.FindName("ConfigEmptyText")).Visibility);
            Assert.Equal(Visibility.Visible, ((FrameworkElement)pCfgDlg.DetailPanel.FindName("DiscoveredConfigsList")).Visibility);
            Assert.Equal(Visibility.Visible, ((FrameworkElement)pCfgDlg.DetailPanel.FindName("ConfigureBtn")).Visibility);
            pCfgDlg.Close();
        });
    }

    [Fact]
    public void ScopeAssignment_PersistsAcrossViewRecreation_GlobalAndPerInstance()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "cs2v2_cards_scope_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            var install = new Installation(tempRoot, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
            install.PrepareRoot();
            Directory.CreateDirectory(Path.GetDirectoryName(install.Executable)!);
            File.WriteAllText(install.Executable, "fake-cs2");

            string csgoDir = Path.Combine(install.BaseDirectory, "game", "csgo");
            Directory.CreateDirectory(csgoDir);
            File.WriteAllText(Path.Combine(csgoDir, "gameinfo.gi"), "\"GameInfo\" {\n\tFileSystem {\n\t\tSearchPaths {\n\t\t\tGame csgo/addons/metamod\n\t\t\tGame csgo\n\t\t}\n\t}\n}\n");
            string addons = Path.Combine(csgoDir, "addons");
            Directory.CreateDirectory(Path.Combine(addons, "metamod", "bin", "win64"));
            File.WriteAllText(Path.Combine(addons, "metamod", "bin", "win64", "metamod.2.cs2.dll"), "mm");
            Directory.CreateDirectory(Path.Combine(addons, "counterstrikesharp", "bin", "win64"));
            File.WriteAllText(Path.Combine(addons, "counterstrikesharp", "bin", "win64", "counterstrikesharp.dll"), "css");

            // Create legacy plugin directly in shared base
            string legacyDir = Path.Combine(addons, "counterstrikesharp", "plugins", "PersistMod");
            Directory.CreateDirectory(legacyDir);
            File.WriteAllText(Path.Combine(legacyDir, "PersistMod.dll"), "MZ-fake");

            RunSta(() =>
            {
                using var http = new HttpClient(new StubHandler());
                var pluginSvc1 = new PluginManagerService(http);
                var fwSvc1 = new FrameworkManagerService(http);
                using var vm1 = new PanelViewModel();
                using var view1 = new ExtensionsView(vm1, () => install, null, () => http, () => false, null, () => { }, pluginSvc1, fwSvc1);
                PumpTask(view1.RefreshAllAsync());

                var list1 = (ListBox)view1.FindName("ComponentsList");
                var initial = list1.Items.Cast<ExtensionComponentItem>().Single(i => i.Name == "PersistMod");
                Assert.Equal("Legado (por migrar)", initial.ScopeBadgeText);

                // Migrate Legado -> Por instância (lab-01, lab-02)
                var fws = PumpTask(fwSvc1.InspectAsync(install, null, null));
                PumpTask(pluginSvc1.MigrateOrChangeScopeAsync(install, initial.Plugin!, PluginScopeSelection.ForInstances(["lab-01", "lab-02"]), fws));

                // Reopen (brand new view + services) -> card MUST show Por instância (2)
                var pluginSvc2 = new PluginManagerService(http);
                var fwSvc2 = new FrameworkManagerService(http);
                using var vm2 = new PanelViewModel();
                using var view2 = new ExtensionsView(vm2, () => install, null, () => http, () => false, null, () => { }, pluginSvc2, fwSvc2);
                PumpTask(view2.RefreshAllAsync());

                var list2 = (ListBox)view2.FindName("ComponentsList");
                var afterPerInst = list2.Items.Cast<ExtensionComponentItem>().Single(i => i.Name == "PersistMod");
                Assert.Equal("Por instância (2)", afterPerInst.ScopeBadgeText);
                Assert.Equal(2, afterPerInst.AssignedInstanceCount);

                // Change back to Global -> reopen -> card MUST show Global
                PumpTask(pluginSvc2.MigrateOrChangeScopeAsync(install, afterPerInst.Plugin!, PluginScopeSelection.Global, fws));
                var pluginSvc3 = new PluginManagerService(http);
                var fwSvc3 = new FrameworkManagerService(http);
                using var vm3 = new PanelViewModel();
                using var view3 = new ExtensionsView(vm3, () => install, null, () => http, () => false, null, () => { }, pluginSvc3, fwSvc3);
                PumpTask(view3.RefreshAllAsync());

                var list3 = (ListBox)view3.FindName("ComponentsList");
                var afterGlobal = list3.Items.Cast<ExtensionComponentItem>().Single(i => i.Name == "PersistMod");
                Assert.Equal("Global", afterGlobal.ScopeBadgeText);
            });
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}