using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.Controls;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.ViewModels;
using CS2Servers.Desktop.Views;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class Stage161PluginCardsTests
{
    private static void RunSta(Action action)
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

                action();
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new Exception("STA test failed.", failure);
    }

    [Fact]
    public void ExtensionComponentItem_UsesStrictLabelsAndNeverClaimsUpToDateBeforeCheck()
    {
        var unverifiedPlugin = new InstalledPluginInfo(
            "css:unverified",
            "UnverifiedMod",
            "CounterStrikeSharp",
            "1.0.0",
            "dev",
            "Not checked yet.",
            ["CounterStrikeSharp"],
            PluginSourceKind.GitHubRelease,
            "dev/unverified",
            true,
            "C:\\temp\\unv",
            false,
            null,
            PluginServerLoadState.Unknown,
            "Não consultado",
            GitHubRepository: "dev/unverified",
            InstalledRelease: "1.0.0",
            LatestAvailableVersion: null,
            LastCheckedUtc: null,
            UpdatePolicy: PluginUpdatePolicy.Manual);

        var upToDatePlugin = unverifiedPlugin with
        {
            Id = "css:checked",
            Name = "CheckedMod",
            LatestAvailableVersion = "1.0.0",
            LastCheckedUtc = DateTimeOffset.UtcNow,
            ServerLoadState = PluginServerLoadState.ConfirmedLoaded,
            ServerLoadDetail = "Loaded in server"
        };

        var updateAvailablePlugin = upToDatePlugin with
        {
            Id = "css:inventorysimulator",
            Name = "InventorySimulator",
            Author = "ianlucas",
            GitHubRepository = "ianlucas/cs2-css-inventory-simulator",
            InstalledRelease = "3.8.4",
            InternalDllVersion = "1.0.0+0fa7549f2bb84c9bc07d0762eb2e23c2f8425df6",
            LatestAvailableVersion = "3.9.0",
            UpdatePolicy = PluginUpdatePolicy.Automatic
        };

        var unverifiedMetamod = new FrameworkStatus(
            FrameworkKind.MetamodSource,
            "Metamod:Source",
            "https://github.com/alliedmodders/metamod-source",
            "alliedmodders/metamod-source",
            true,
            "2.0.0.1494",
            null,
            16,
            null,
            ["CS2 Base (game/csgo)"],
            true,
            false,
            "Instalado",
            "C:\\temp\\mm",
            PluginServerLoadState.Unknown,
            "Presença no disco não comprova carregamento.");

        var cs2Fixes = new FrameworkStatus(
            FrameworkKind.Cs2Fixes,
            "CS2Fixes (Opcional)",
            "https://github.com/Source2ZE/CS2Fixes",
            "Source2ZE/CS2Fixes",
            false,
            null,
            "1.2.0",
            null,
            null,
            ["Metamod:Source"],
            true,
            false,
            "Não instalado",
            "C:\\temp\\cs2fixes",
            PluginServerLoadState.Unknown,
            "Não instalado");

        RunSta(() =>
        {
            var unvCard = new ExtensionComponentItem(unverifiedPlugin);
            Assert.Equal(ExtensionVersionState.Unverified, unvCard.VersionState);
            Assert.Equal("Não verificado", unvCard.InstallStateLabel);
            Assert.Equal("Não verificado", unvCard.UpdateColumnText);
            Assert.Equal("RCON não verificado", unvCard.ServerLoadLabel);
            Assert.Equal("Configurar", unvCard.CardPrimaryActionLabel);
            Assert.Equal("Configurar", unvCard.PrimaryActionLabel);
            Assert.False(unvCard.HasLastCheckedTime);
            Assert.Equal(string.Empty, unvCard.CardLastCheckedText);

            var okCard = new ExtensionComponentItem(upToDatePlugin);
            Assert.Equal(ExtensionVersionState.UpToDate, okCard.VersionState);
            Assert.Equal("Atualizado", okCard.InstallStateLabel);
            Assert.Equal("Em dia", okCard.UpdateColumnText);
            Assert.Equal("Carregado no servidor", okCard.ServerLoadLabel);
            Assert.Equal("RCON OK", okCard.ShortRconTag);
            Assert.True(okCard.HasLastCheckedTime);
            Assert.StartsWith("Verificado:", okCard.CardLastCheckedText);

            var updCard = new ExtensionComponentItem(updateAvailablePlugin);
            Assert.Equal(ExtensionVersionState.UpdateAvailable, updCard.VersionState);
            Assert.Equal("v3.8.4", updCard.InstalledVersion);
            Assert.Equal("v3.9.0", updCard.LatestVersion);
            Assert.Equal("Atualização disponível", updCard.InstallStateLabel);
            Assert.Equal("→ v3.9.0", updCard.UpdateColumnText);
            Assert.True(updCard.ShowCardUpdateBadge);
            Assert.Equal("Atualização: v3.9.0", updCard.CardUpdateText);
            Assert.Equal("Ativa", updCard.AutoUpdateLabel);
            Assert.Equal("Configurar", updCard.CardPrimaryActionLabel);
            Assert.True(updCard.BelongsToUpdatesTab);
            Assert.True(updCard.MatchesQuery("ianlucas"));

            var mmCard = new ExtensionComponentItem(unverifiedMetamod);
            Assert.Equal(ExtensionVersionState.Unverified, mmCard.VersionState);
            Assert.Equal("Não verificado", mmCard.InstallStateLabel);
            Assert.Equal("Base partilhada", mmCard.ScopeBadgeText);
            Assert.Equal("Detalhes", mmCard.CardPrimaryActionLabel);
            Assert.Equal("RCON não verificado", mmCard.ServerLoadLabel);
            Assert.False(mmCard.HasRconIndicator);

            var fixesCard = new ExtensionComponentItem(cs2Fixes);
            Assert.Equal(ExtensionComponentCategory.Extension, fixesCard.Category);
            Assert.Equal("Extensão", fixesCard.CategoryLabel);
            Assert.Equal(ExtensionVersionState.NotInstalled, fixesCard.VersionState);
            Assert.Equal("Não instalado", fixesCard.InstallStateLabel);
            Assert.Equal("Base partilhada", fixesCard.ScopeBadgeText);
            Assert.True(fixesCard.BelongsToAvailableTab);
            Assert.Equal("Instalar", fixesCard.CardPrimaryActionLabel);
            Assert.Equal("Instalar", fixesCard.PrimaryActionLabel);
        });
    }

    [Fact]
    public void ExtensionsView_HidesGlobalRightPanelAndSupportsConditionalTabsAndNarrowMode()
    {
        RunSta(() =>
        {
            using var vm = new PanelViewModel();
            Assert.True(vm.IsGlobalRightPanelActive);
            vm.ActiveSection = NavSection.Extensions;
            Assert.False(vm.IsGlobalRightPanelActive);
            Assert.Equal("Plugins e Extensões", vm.ActiveSectionTitle);

            Assert.Equal("Instalados", ExtensionsView.FormatConditionalTabLabel("Instalados", 0));
            Assert.Equal("Instalados (3)", ExtensionsView.FormatConditionalTabLabel("Instalados", 3));
            Assert.Equal(1, ExtensionsView.CalculateCardGridColumns(560));
            Assert.Equal(2, ExtensionsView.CalculateCardGridColumns(760));
            Assert.Equal(3, ExtensionsView.CalculateCardGridColumns(1140));

            var http = new HttpClient(new StubHandler());
            using var view = new ExtensionsView(vm, () => null, null, () => http, () => false, null, () => { });

            var opBanner = Assert.IsType<Border>(view.FindName("ActiveOperationBanner"));
            Assert.Equal(Visibility.Collapsed, opBanner.Visibility);

            view.ApplyResponsiveLayout(560, 560);
            Assert.Equal(1, view.CardGridColumns);
            view.ApplyResponsiveLayout(760, 560);
            Assert.Equal(2, view.CardGridColumns);
            view.ApplyResponsiveLayout(1138, 700);
            Assert.Equal(3, view.CardGridColumns);

            var mm = new FrameworkStatus(FrameworkKind.MetamodSource, "Metamod:Source", "https://github.com/alliedmodders/metamod-source", "alliedmodders/metamod-source", true, "2.0.0.1494", null, 16, null, [], true, false, "Instalado", "C:\\mm", PluginServerLoadState.Unknown, "RCON não verificado");
            var css = new FrameworkStatus(FrameworkKind.CounterStrikeSharp, "CounterStrikeSharp", "https://github.com/roflmuffin/CounterStrikeSharp", "roflmuffin/CounterStrikeSharp", true, "v1.0.381", null, null, null, ["Metamod:Source"], true, false, "Instalado", "C:\\css", PluginServerLoadState.Unknown, "RCON não verificado");
            var fixes = new FrameworkStatus(FrameworkKind.Cs2Fixes, "CS2Fixes (Opcional)", "https://github.com/Source2ZE/CS2Fixes", "Source2ZE/CS2Fixes", false, null, null, null, null, ["Metamod:Source"], true, false, "Não instalado", "C:\\fixes", PluginServerLoadState.Unknown, "Não instalado");

            view.LoadSnapshotForPresentation([mm, css, fixes], [], []);

            Assert.Equal("Instalados (2)", ((RadioButton)view.FindName("TabInstalledBtn")).Content);
            Assert.Equal("Disponíveis (1)", ((RadioButton)view.FindName("TabAvailableBtn")).Content);
            Assert.Equal("Atualizações", ((RadioButton)view.FindName("TabUpdatesBtn")).Content);
            Assert.Equal("Histórico", ((RadioButton)view.FindName("TabHistoryBtn")).Content);

            Assert.Equal("Não verificado", ((TextBlock)view.FindName("StripMetamodState")).Text);
            Assert.Equal("Não verificado", ((TextBlock)view.FindName("StripCssState")).Text);

            view.SelectFrameworkByKind(FrameworkKind.MetamodSource, openDialog: false);
            var list = Assert.IsType<ListBox>(view.FindName("ComponentsList"));
            Assert.Equal("Metamod:Source", (list.SelectedItem as ExtensionComponentItem)?.Name);

            // Rebind / refresh mantém seleção
            view.LoadSnapshotForPresentation([mm, css, fixes], [], []);
            Assert.Equal("Metamod:Source", (list.SelectedItem as ExtensionComponentItem)?.Name);
        });
    }

    [Fact]
    public void ExtensionsModals_InstantiateAndRenderCleanlyInSta()
    {
        RunSta(() =>
        {
            using var vm = new PanelViewModel();
            var http = new HttpClient(new StubHandler());
            var pluginSvc = new PluginManagerService(http);

            using var view = new ExtensionsView(vm, () => null, null, () => http, () => false, null, () => { });
            Assert.NotNull(view.FindName("ComponentsList"));
            Assert.NotNull(view.FindName("HistoryList"));
            Assert.NotNull(view.FindName("FrameworkStripMetamodBtn"));
            Assert.NotNull(view.FindName("FrameworkStripCssBtn"));
            Assert.NotNull(view.FindName("OpenSettingsBtn"));
            Assert.NotNull(view.FindName("OpenQueueBtn"));
            Assert.NotNull(view.FindName("CategoryFilterBox"));
            Assert.NotNull(view.FindName("ScopeFilterBox"));
            Assert.NotNull(view.FindName("StateFilterBox"));
            Assert.NotNull(view.FindName("ComponentSearchBox"));

            var importDlg = new PluginImportDialog(null, pluginSvc, () => [], null, "https://github.com/abnerfs/cs2-rockthevote.git", autoAnalyze: false);
            Assert.Equal("Importar plugin — GitHub ou ZIP local", importDlg.Title);
            importDlg.Close();

            var histPlugin = new InstalledPluginInfo(
                "css:rockthevote", "RockTheVote", "CounterStrikeSharp", "1.8.5", "abnerfs", "Map voting plugin",
                ["Metamod:Source", "CounterStrikeSharp"], PluginSourceKind.GitHubRelease, "abnerfs/cs2-rockthevote@v1.8.5",
                true, "C:\\temp\\rtv", false, null, PluginServerLoadState.Unknown, "Estado desconhecido",
                GitHubRepository: "abnerfs/cs2-rockthevote", InstalledRelease: "1.8.5", InternalDllVersion: "1.8.5",
                AssetUsed: "RockTheVote_v1.8.5.zip", PackageSha256: "abcdef0123456789", InstalledAtUtc: DateTimeOffset.UtcNow,
                VersionHistory: [new PluginVersionHistoryEntry("1.8.4", "1.8.4", "RockTheVote_v1.8.4.zip", "1111222233334444", PluginSourceKind.GitHubRelease, "abnerfs/cs2-rockthevote@v1.8.4", DateTimeOffset.UtcNow.AddDays(-1))]);

            var detailsDlg = new ExtensionDetailsDialog(null, new ExtensionComponentItem(histPlugin), focusDependencies: true);
            Assert.Equal("Dependências · RockTheVote", detailsDlg.Title);
            Assert.NotNull(detailsDlg.DetailPanel);
            Assert.True(detailsDlg.DetailPanel.ShowCloseButton);
            detailsDlg.Close();

            var settingsDlg = new ExtensionAutoUpdateSettingsDialog(null, new PluginAutoUpdateSettings(), serviceAvailable: true);
            Assert.Equal("Configurações de atualização automática", settingsDlg.Title);
            settingsDlg.Close();

            var histDlg = new PluginVersionHistoryDialog(null, histPlugin);
            Assert.Equal("Detalhes e histórico · RockTheVote", histDlg.Title);
            histDlg.Close();
        });
    }

    [Fact]
    public async Task ExtensionsView_IsolatedTempBase_ZipImportToggleConfigAndRemoveFlow()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "cs2v2_ext_e2e_" + Guid.NewGuid().ToString("N")[..8]);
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

            // Criar ZIP de plugin válido mínimo com DLL + config JSON
            string zipPath = Path.Combine(tempRoot, "DemoTestPlugin.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var dllEntry = zip.CreateEntry("addons/counterstrikesharp/plugins/DemoTestPlugin/DemoTestPlugin.dll");
                using (var s = dllEntry.Open())
                using (var w = new StreamWriter(s))
                    w.Write("MZ-fake-dll");

                var cfgEntry = zip.CreateEntry("addons/counterstrikesharp/configs/plugins/DemoTestPlugin/DemoTestPlugin.json");
                using (var s = cfgEntry.Open())
                using (var w = new StreamWriter(s))
                    w.Write("{\"Enabled\": true}");
            }

            using var http = new HttpClient(new StubHandler());
            var pluginSvc = new PluginManagerService(http);
            var fwSvc = new FrameworkManagerService(http);
            var cfgSvc = new PluginConfigService();

            var imported = await pluginSvc.ImportFromZipAsync(install, zipPath);
            Assert.Equal("DemoTestPlugin", imported.Name);

            var fws = await fwSvc.InspectAsync(install, null, null);
            var scanned = await pluginSvc.ScanPluginsAsync(install, fws, null, null);
            var match = Assert.Single(scanned, p => p.Name.Equals("DemoTestPlugin", StringComparison.OrdinalIgnoreCase));

            var itemUnverified = new ExtensionComponentItem(match);
            Assert.Equal(ExtensionVersionState.Unverified, itemUnverified.VersionState);
            Assert.Equal("Não verificado", itemUnverified.InstallStateLabel);
            Assert.NotEqual("Atualizado", itemUnverified.InstallStateLabel);

            var configs = cfgSvc.DiscoverConfigs(install, match.Name);
            Assert.NotEmpty(configs);

            await pluginSvc.SetPluginEnabledAsync(install, match, false);
            var afterDisable = (await pluginSvc.ScanPluginsAsync(install, fws, null, null))
                .Single(p => p.Name.Equals("DemoTestPlugin", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("Desativado", new ExtensionComponentItem(afterDisable).InstallStateLabel);

            await pluginSvc.SetPluginEnabledAsync(install, afterDisable, true);
            var afterEnable = (await pluginSvc.ScanPluginsAsync(install, fws, null, null))
                .Single(p => p.Name.Equals("DemoTestPlugin", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("Não verificado", new ExtensionComponentItem(afterEnable).InstallStateLabel);

            await pluginSvc.RemovePluginAsync(install, afterEnable);
            var afterRemove = await pluginSvc.ScanPluginsAsync(install, fws, null, null);
            Assert.DoesNotContain(afterRemove, p => p.Name.Equals("DemoTestPlugin", StringComparison.OrdinalIgnoreCase));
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
