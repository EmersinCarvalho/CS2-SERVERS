using System.IO;
using System.Windows;
using System.Windows.Controls;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Observation;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.Services;
using CS2Servers.Desktop.ViewModels;
using CS2Servers.Desktop.Views;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class PluginScopeUiTests
{
    private static void EnsureDesignSystemLoaded()
    {
        var dict = new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/CS2Servers.Desktop;component/Themes/DesignSystem.xaml", UriKind.Absolute)
        };
        if (Application.Current is { } app && !app.Resources.MergedDictionaries.Any(d => d.Source == dict.Source))
            app.Resources.MergedDictionaries.Add(dict);
    }

    private static void PumpUntilComplete(Task task, int timeoutMs = 15000)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        var timer = new System.Windows.Threading.DispatcherTimer(
            TimeSpan.FromMilliseconds(timeoutMs),
            System.Windows.Threading.DispatcherPriority.Send,
            (s, _) =>
            {
                ((System.Windows.Threading.DispatcherTimer)s!).Stop();
                frame.Continue = false;
            },
            System.Windows.Threading.Dispatcher.CurrentDispatcher);
        if (!task.IsCompleted)
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        timer.Stop();
        if (!task.IsCompleted)
            throw new TimeoutException($"Async UI operation timed out after {timeoutMs}ms.");
        task.GetAwaiter().GetResult();
    }

    private static void RunOnSta(Action body)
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
            throw new Xunit.Sdk.XunitException($"STA PluginScopeUiTests failed: {failure}");
    }

    [Fact]
    public void ExtensionComponentItem_ExposesScopeAndExcludesFrameworks()
    {
        RunOnSta(() =>
        {
            var mm = new FrameworkStatus(FrameworkKind.MetamodSource, "Metamod:Source", "https://example.com", "alliedmodders/metamod-source", true, "2.0.0", "2.0.0", 18, 18, [], true, false, "OK", "C:\\mm");
            var css = new FrameworkStatus(FrameworkKind.CounterStrikeSharp, "CounterStrikeSharp", "https://example.com", "roflmuffin/CounterStrikeSharp", true, "v1.0.381", "v1.0.381", 18, 18, ["Metamod:Source"], true, false, "OK", "C:\\css");

            var pGlobal = new InstalledPluginInfo("css:g", "GlobalP", "CounterStrikeSharp", "1.0.0", "Dev", "Desc", [], PluginSourceKind.LocalZip, "g.zip", true, "C:\\g", false, null, PluginServerLoadState.Unknown, "N/A", Scope: PluginScopeKind.Global);
            var pOnlyA = new InstalledPluginInfo("css:a@srv-a", "OnlyA", "CounterStrikeSharp", "1.0.0", "Dev", "Desc", [], PluginSourceKind.LocalZip, "a.zip", true, "C:\\a", false, null, PluginServerLoadState.Unknown, "N/A", Scope: PluginScopeKind.PerInstance, TargetInstanceId: "srv-a");
            var pLegacy = new InstalledPluginInfo("css:l", "LegacyP", "CounterStrikeSharp", "1.0.0", "Dev", "Desc", [], PluginSourceKind.SharedBase, "l.zip", true, "C:\\l", false, null, PluginServerLoadState.Unknown, "N/A", Scope: PluginScopeKind.LegacyShared);

            var itemMm = new ExtensionComponentItem(mm);
            var itemCss = new ExtensionComponentItem(css);
            var itemG = new ExtensionComponentItem(pGlobal);
            var itemA = new ExtensionComponentItem(pOnlyA);
            var itemL = new ExtensionComponentItem(pLegacy);

            Assert.False(itemMm.CanManageScope);
            Assert.Equal("Base partilhada", itemMm.ScopeBadgeText);
            Assert.False(itemCss.CanManageScope);
            Assert.Equal("Base partilhada", itemCss.ScopeBadgeText);

            Assert.True(itemG.CanManageScope);
            Assert.Equal("Global", itemG.ScopeBadgeText);
            Assert.False(itemG.IsLegacyUnmigrated);

            Assert.True(itemA.CanManageScope);
            Assert.Equal("Por instância (1)", itemA.ScopeBadgeText);
            Assert.Contains("srv-a", itemA.EffectiveRuntimePath);
            Assert.True(itemA.MatchesQuery("srv-a"));

            Assert.True(itemL.CanManageScope);
            Assert.Equal("Legado (por migrar)", itemL.ScopeBadgeText);
            Assert.True(itemL.IsLegacyUnmigrated);
        });
    }

    [Fact]
    public void ExtensionsView_ServerFilterShowsEffectivePluginsOnly_AndUpdatesTabCounts()
    {
        RunOnSta(() =>
        {
            EnsureDesignSystemLoaded();

            using var panel = new PanelViewModel();
            using var view = new ExtensionsView(
                panel,
                () => null,
                rconService: null,
                resolveHttp: () => null,
                hasActiveInstances: () => false,
                createRecoveryPoint: null,
                onExtensionsChanged: () => { });

            var fws = new[]
            {
                new FrameworkStatus(FrameworkKind.MetamodSource, "Metamod:Source", "https://example.com", "alliedmodders/metamod-source", true, "2.0.0", "2.0.0", 18, 18, [], true, false, "OK", "C:\\mm"),
                new FrameworkStatus(FrameworkKind.CounterStrikeSharp, "CounterStrikeSharp", "https://example.com", "roflmuffin/CounterStrikeSharp", true, "v1.0.381", "v1.0.381", 18, 18, ["Metamod:Source"], true, false, "OK", "C:\\css")
            };
            var plugins = new[]
            {
                new InstalledPluginInfo("css:global", "GlobalMod", "CounterStrikeSharp", "1.0.0", "Dev", "Desc", [], PluginSourceKind.LocalZip, "g.zip", true, "C:\\g", false, null, PluginServerLoadState.Unknown, "N/A", Scope: PluginScopeKind.Global),
                new InstalledPluginInfo("css:onlya@srv-a", "OnlyAMod", "CounterStrikeSharp", "1.0.0", "Dev", "Desc", [], PluginSourceKind.LocalZip, "a.zip", true, "C:\\a", false, null, PluginServerLoadState.Unknown, "N/A", Scope: PluginScopeKind.PerInstance, TargetInstanceId: "srv-a"),
                new InstalledPluginInfo("css:onlyb@srv-b", "OnlyBMod", "CounterStrikeSharp", "1.0.0", "Dev", "Desc", [], PluginSourceKind.LocalZip, "b.zip", true, "C:\\b", false, null, PluginServerLoadState.Unknown, "N/A", Scope: PluginScopeKind.PerInstance, TargetInstanceId: "srv-b")
            };

            view.LoadSnapshotForPresentation(fws, plugins);
            var list = (ListBox)view.FindName("ComponentsList");
            var installedTab = (RadioButton)view.FindName("TabInstalledBtn");

            // All instances view shows Global + OnlyA + OnlyB + 2 frameworks = 5 installed
            var allNames = list.Items.Cast<ExtensionComponentItem>().Select(i => i.Name).ToArray();
            Assert.Contains("GlobalMod", allNames);
            Assert.Contains("OnlyAMod", allNames);
            Assert.Contains("OnlyBMod", allNames);
            Assert.Equal("Instalados (5)", installedTab.Content);

            // Effective view for srv-a: frameworks + GlobalMod + OnlyAMod = 4 installed (NO OnlyBMod!)
            view.SelectServerViewForTesting("srv-a");
            var namesA = list.Items.Cast<ExtensionComponentItem>().Select(i => i.Name).ToArray();
            Assert.Contains("GlobalMod", namesA);
            Assert.Contains("OnlyAMod", namesA);
            Assert.DoesNotContain("OnlyBMod", namesA);
            Assert.Equal("Instalados (4)", installedTab.Content);

            // Effective view for srv-b: frameworks + GlobalMod + OnlyBMod = 4 installed (NO OnlyAMod!)
            view.SelectServerViewForTesting("srv-b");
            var namesB = list.Items.Cast<ExtensionComponentItem>().Select(i => i.Name).ToArray();
            Assert.Contains("GlobalMod", namesB);
            Assert.Contains("OnlyBMod", namesB);
            Assert.DoesNotContain("OnlyAMod", namesB);
            Assert.Equal("Instalados (4)", installedTab.Content);
        });
    }

    [Fact]
    public void ExtensionsView_DisambiguatesDuplicateServerNames_AndPersistsSelectedInstanceId()
    {
        RunOnSta(() =>
        {
            EnsureDesignSystemLoaded();

            using var panel = new PanelViewModel();
            var inst1 = new CatalogInstance("server-2b67eb61538f", "Meu Servidor CS2", "Host", "de_mirage", "casual", 27019, 12, 64, false, [], false);
            var inst2 = new CatalogInstance("server-71070503d9d8", "Meu Servidor CS2", "Host", "de_mirage", "casual", 27015, 12, 64, false, [], false);
            panel.ShowProfile(
                "profile",
                [inst1, inst2],
                id => InstanceRuntimeSnapshot.Initial(id),
                id => new InstanceObservationSnapshot(id, null, ObservationConfidence.Unknown, null, ObservationConfidence.Unknown, null, ObservationConfidence.Unknown, new PlayerCountObservation(null, 12, ObservationConfidence.Unknown, "Desconhecido")),
                port => new LocalConnectionInfo("127.0.0.1", port, $"127.0.0.1:{port}", $"connect 127.0.0.1:{port}", $"steam://connect/127.0.0.1:{port}", true));

            using var view = new ExtensionsView(
                panel,
                () => null,
                rconService: null,
                resolveHttp: () => null,
                hasActiveInstances: () => false,
                createRecoveryPoint: null,
                onExtensionsChanged: () => { });

            view.SyncInstanceSwitcherForTesting();
            var switcher = (ComboBox)view.FindName("ExtInstanceSwitcher");
            var labels = switcher.Items.Cast<object>().Select(x => x.ToString() ?? string.Empty).ToArray();

            Assert.Equal(3, labels.Length);
            Assert.Contains(labels, l => l.Contains("27019") && l.Contains("server-2b67eb61538f"));
            Assert.Contains(labels, l => l.Contains("27015") && l.Contains("server-71070503d9d8"));

            // Select second instance and persist/restore UI state
            switcher.SelectedIndex = 1;
            var cache = new ModuleUiStateCache();
            view.SaveUiState(cache);
            var saved = cache.TryGet(NavSection.Extensions);
            Assert.NotNull(saved);
            Assert.Equal("server-2b67eb61538f", saved!.SelectedInstanceId);

            using var restoredView = new ExtensionsView(
                panel,
                () => null,
                rconService: null,
                resolveHttp: () => null,
                hasActiveInstances: () => false,
                createRecoveryPoint: null,
                onExtensionsChanged: () => { });
            restoredView.RestoreUiState(cache);
            var restoredSwitcher = (ComboBox)restoredView.FindName("ExtInstanceSwitcher");
            Assert.Contains("server-2b67eb61538f", restoredSwitcher.SelectedItem?.ToString() ?? string.Empty);
        });
    }

    [Fact]
    public void ExtensionsView_WorkerRconDelegate_UpdatesPluginLoadedState_AndShowsBrokenJunctionBanner()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "cs2-ext-ui-" + Guid.NewGuid().ToString("N"));
        try
        {
            var install = new Installation(tempRoot);
            install.PrepareRoot();
            string sharedCss = InstancePluginRuntimeMaterializer.GetSharedCssRoot(install.BaseDirectory);
            Directory.CreateDirectory(Path.Combine(sharedCss, "bin", "win64"));
            Directory.CreateDirectory(Path.Combine(sharedCss, "plugins"));
            File.WriteAllBytes(Path.Combine(sharedCss, "bin", "win64", "counterstrikesharp.dll"), [1, 2, 3]);
            string csgoDir = Path.Combine(install.BaseDirectory, "game", "csgo");
            Directory.CreateDirectory(Path.Combine(csgoDir, "addons", "metamod", "bin", "win64"));
            File.WriteAllBytes(Path.Combine(csgoDir, "addons", "metamod", "bin", "win64", "metamod.2.cs2.dll"), [1, 2, 3]);
            File.WriteAllText(Path.Combine(csgoDir, "gameinfo.gi"), "SearchPaths { Game csgo/addons/metamod }");

            string bricsDir = Path.Combine(InstancePluginRuntimeMaterializer.GetInstancePluginsDirectory(install.Root, "server-2b67eb61538f"), "Brics");
            Directory.CreateDirectory(bricsDir);
            File.WriteAllBytes(Path.Combine(bricsDir, "Brics.dll"), [1, 2, 3]);

            // Add a dangling junction to verify diagnostic banner
            string goneTarget = Path.Combine(tempRoot, "gone");
            Directory.CreateDirectory(goneTarget);
            string brokenLink = Path.Combine(InstancePluginRuntimeMaterializer.GetInstancePluginsDirectory(install.Root, "server-2b67eb61538f"), "BrokenLink");
            DirectoryJunctionHelper.CreateJunction(brokenLink, goneTarget);
            Directory.Delete(goneTarget, recursive: true);

            RunOnSta(() =>
            {
                EnsureDesignSystemLoaded();

                using var panel = new PanelViewModel();
                var inst = new CatalogInstance("server-2b67eb61538f", "Meu Servidor CS2", "Host", "de_mirage", "casual", 27019, 12, 64, false, [], false);
                panel.ShowProfile(
                    "profile",
                    [inst],
                    id => new InstanceRuntimeSnapshot(id, InstanceLifecycleState.Ready, "Online", "OK", Guid.NewGuid(), 1, 1234, DateTimeOffset.UtcNow, 27019, 27019, true, true, null),
                    id => new InstanceObservationSnapshot(id, null, ObservationConfidence.Unknown, null, ObservationConfidence.Unknown, null, ObservationConfidence.Unknown, new PlayerCountObservation(null, 12, ObservationConfidence.Unknown, "Desconhecido")),
                    port => new LocalConnectionInfo("127.0.0.1", port, $"127.0.0.1:{port}", $"connect 127.0.0.1:{port}", $"steam://connect/127.0.0.1:{port}", true));

                using var view = new ExtensionsView(
                    panel,
                    () => install,
                    rconService: null,
                    resolveHttp: () => null,
                    hasActiveInstances: () => false,
                    createRecoveryPoint: null,
                    onExtensionsChanged: () => { },
                    sendRconCommand: (id, port, cmd, _) => Task.FromResult<IReadOnlyList<string>>(cmd switch
                    {
                        "meta version" => ["Metamod:Source version 2.0.0.1494"],
                        "meta list" => ["Listing 1 plugin:", "[01] CounterStrikeSharp (v1.0.381)"],
                        "css_plugins list" => ["[#1:LOADED]: \"Brics\" (2.4.8)"],
                        _ => []
                    }));

                view.SyncInstanceSwitcherForTesting();
                var switcher = (ComboBox)view.FindName("ExtInstanceSwitcher");
                switcher.SelectedIndex = 1;

                // Execute Refresh + RCON check with WPF Dispatcher pumping
                PumpUntilComplete(view.RefreshAllAsync());

                var banner = (Border)view.FindName("FeedbackBanner");
                var feedbackText = (TextBlock)view.FindName("FeedbackText");
                var actionBtn = (Button)view.FindName("FeedbackActionBtn");
                Assert.Equal(Visibility.Visible, banner.Visibility);
                Assert.Contains("Junção NTFS partida", feedbackText.Text);
                Assert.Equal("Reparar junções", actionBtn.Content);

                PumpUntilComplete(view.CheckServerPluginsForTestingAsync());

                var list = (ListBox)view.FindName("ComponentsList");
                var bricsItem = list.Items.Cast<ExtensionComponentItem>().Single(i => i.Name == "Brics");
                Assert.Equal(PluginServerLoadState.ConfirmedLoaded, bricsItem.ServerLoadState);
                Assert.Equal("Carregado no servidor", bricsItem.ServerLoadLabel);
                Assert.Equal("Servidor: Carregado", bricsItem.CardServerStatusText);
                Assert.False(bricsItem.ShowCardServerError);
            });
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                DirectoryJunctionHelper.SafeDeleteDirectoryPreservingJunctionTargets(tempRoot);
        }
    }

    [Fact]
    public void ExtensionComponentItem_SeparatesDiskUpdateStateFromServerLoadState()
    {
        RunOnSta(() =>
        {
            var checkedAt = DateTimeOffset.UtcNow;

            var unverifiedServer = new InstalledPluginInfo(
                "css:brics@srv-a", "Brics", "CounterStrikeSharp", "2.4.8", "Dev", "Desc", [],
                PluginSourceKind.GitHubRelease, "owner/repo", true, "C:\\brics", false, null,
                PluginServerLoadState.Unknown, "Não confirmado.",
                GitHubRepository: "owner/repo", LatestAvailableVersion: "2.4.8", LastCheckedUtc: checkedAt,
                CheckOutcome: ExtensionCheckOutcome.UpToDate, Scope: PluginScopeKind.PerInstance, TargetInstanceId: "srv-a");

            var itemUnknown = new ExtensionComponentItem(unverifiedServer);
            Assert.Equal("Atualizado", itemUnknown.InstallStateLabel);
            Assert.Equal("Servidor: Não verificado", itemUnknown.CardServerStatusText);
            Assert.False(itemUnknown.ShowCardServerError);
            Assert.Contains("disco", itemUnknown.InstallStateTooltip, StringComparison.OrdinalIgnoreCase);

            var failedServer = unverifiedServer with
            {
                ServerLoadState = PluginServerLoadState.FailedToLoad,
                ServerLoadDetail = "CounterStrikeSharp não inicializou o runtime .NET ('css_plugins' indisponível)."
            };
            var itemFailed = new ExtensionComponentItem(failedServer);
            Assert.Equal("Servidor: Falha ao carregar", itemFailed.CardServerStatusText);
            Assert.True(itemFailed.ShowCardServerError);
            Assert.Contains(".NET", itemFailed.CardServerErrorText, StringComparison.OrdinalIgnoreCase);

            var loadedServer = unverifiedServer with
            {
                ServerLoadState = PluginServerLoadState.ConfirmedLoaded,
                ServerLoadDetail = "[#1:LOADED]: \"Brics\" (2.4.8)"
            };
            var itemLoaded = new ExtensionComponentItem(loadedServer);
            Assert.Equal("Atualizado", itemLoaded.InstallStateLabel);
            Assert.Equal("Servidor: Carregado", itemLoaded.CardServerStatusText);
            Assert.False(itemLoaded.ShowCardServerError);
        });
    }

    [Fact]
    public void ExtensionsView_RepairThenNavigateAndRecreateView_WarningDoesNotReturn()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "cs2-ext-repair-" + Guid.NewGuid().ToString("N"));
        try
        {
            var install = new Installation(tempRoot);
            install.PrepareRoot();
            string sharedCss = InstancePluginRuntimeMaterializer.GetSharedCssRoot(install.BaseDirectory);
            Directory.CreateDirectory(Path.Combine(sharedCss, "bin", "win64"));
            Directory.CreateDirectory(Path.Combine(sharedCss, "api"));
            Directory.CreateDirectory(Path.Combine(sharedCss, "dotnet"));
            Directory.CreateDirectory(Path.Combine(sharedCss, "lang"));
            Directory.CreateDirectory(Path.Combine(sharedCss, "plugins"));
            File.WriteAllBytes(Path.Combine(sharedCss, "bin", "win64", "counterstrikesharp.dll"), [1, 2, 3]);
            string csgoDir = Path.Combine(install.BaseDirectory, "game", "csgo");
            Directory.CreateDirectory(Path.Combine(csgoDir, "addons", "metamod", "bin", "win64"));
            File.WriteAllBytes(Path.Combine(csgoDir, "addons", "metamod", "bin", "win64", "metamod.2.cs2.dll"), [1, 2, 3]);
            File.WriteAllText(Path.Combine(csgoDir, "gameinfo.gi"), "SearchPaths { Game csgo/addons/metamod }");

            string bricsDir = Path.Combine(InstancePluginRuntimeMaterializer.GetInstancePluginsDirectory(install.Root, "srv-a"), "Brics");
            Directory.CreateDirectory(bricsDir);
            File.WriteAllBytes(Path.Combine(bricsDir, "Brics.dll"), [1, 2, 3]);

            InstancePluginRuntimeMaterializer.MaterializeForInstance(install, "srv-a");

            // Create a genuinely dangling junction in srv-a
            string goneTarget = Path.Combine(tempRoot, "gone");
            Directory.CreateDirectory(goneTarget);
            string brokenLink = Path.Combine(InstancePluginRuntimeMaterializer.GetInstancePluginsDirectory(install.Root, "srv-a"), "DanglingMod");
            DirectoryJunctionHelper.CreateJunction(brokenLink, goneTarget);
            Directory.Delete(goneTarget, recursive: true);

            RunOnSta(() =>
            {
                EnsureDesignSystemLoaded();

                using var panel = new PanelViewModel();
                var inst = new CatalogInstance("srv-a", "Lab A", "Host", "de_mirage", "casual", 27015, 12, 64, false, [], false);
                panel.ShowProfile(
                    "profile",
                    [inst],
                    id => InstanceRuntimeSnapshot.Initial(id),
                    id => new InstanceObservationSnapshot(id, null, ObservationConfidence.Unknown, null, ObservationConfidence.Unknown, null, ObservationConfidence.Unknown, new PlayerCountObservation(null, 12, ObservationConfidence.Unknown, "Desconhecido")),
                    port => new LocalConnectionInfo("127.0.0.1", port, $"127.0.0.1:{port}", $"connect 127.0.0.1:{port}", $"steam://connect/127.0.0.1:{port}", true));

                using var view1 = new ExtensionsView(
                    panel,
                    () => install,
                    rconService: null,
                    resolveHttp: () => null,
                    hasActiveInstances: () => false,
                    createRecoveryPoint: null,
                    onExtensionsChanged: () => { });

                PumpUntilComplete(view1.RefreshAllAsync());
                Assert.NotNull(view1.LastLayoutReport);
                Assert.False(view1.LastLayoutReport!.IsHealthy);
                var banner1 = (Border)view1.FindName("FeedbackBanner");
                Assert.Equal(Visibility.Visible, banner1.Visibility);

                // Repair junctions
                var repairResult = InstancePluginRuntimeMaterializer.RepairRuntimeJunctions(install, ["srv-a"]);
                Assert.True(repairResult.RemovedBrokenJunctions >= 1);

                // Simulate leaving and returning to the page
                view1.OnNavigatedFrom();
                view1.OnNavigatedTo();
                PumpUntilComplete(view1.RefreshAllAsync());
                Assert.True(view1.LastLayoutReport!.IsHealthy);
                Assert.Equal(Visibility.Collapsed, banner1.Visibility);

                // Simulate full app restart with a brand new ExtensionsView instance
                using var view2 = new ExtensionsView(
                    panel,
                    () => install,
                    rconService: null,
                    resolveHttp: () => null,
                    hasActiveInstances: () => false,
                    createRecoveryPoint: null,
                    onExtensionsChanged: () => { });

                PumpUntilComplete(view2.RefreshAllAsync());
                Assert.NotNull(view2.LastLayoutReport);
                Assert.True(view2.LastLayoutReport!.IsHealthy);
                Assert.Equal(Visibility.Collapsed, ((Border)view2.FindName("FeedbackBanner")).Visibility);
            });
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                DirectoryJunctionHelper.SafeDeleteDirectoryPreservingJunctionTargets(tempRoot);
        }
    }
}

