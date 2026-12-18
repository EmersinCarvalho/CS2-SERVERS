using System.Net;
using System.Net.Http;
using System.Windows;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;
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
    public void ExtensionsView_PluginCardItemDisplaysCleanReleaseVersionAndAllStates()
    {
        var loaded = new InstalledPluginInfo(
            "css:inventorysimulator",
            "InventorySimulator",
            "CounterStrikeSharp",
            "1.0.0+0fa7549f2bb84c9bc07d0762eb2e23c2f8425df6",
            "ianlucas",
            "Integration with inventory simulator.",
            ["CounterStrikeSharp", "Metamod:Source"],
            PluginSourceKind.GitHubRelease,
            "ianlucas/cs2-css-inventory-simulator@3.8.4",
            true,
            "C:\\temp\\inv",
            false,
            null,
            PluginServerLoadState.ConfirmedLoaded,
            "Loaded in server",
            GitHubRepository: "ianlucas/cs2-css-inventory-simulator",
            InstalledRelease: "3.8.4",
            InternalDllVersion: "1.0.0+0fa7549f2bb84c9bc07d0762eb2e23c2f8425df6",
            LatestAvailableVersion: "3.9.0",
            LastCheckedUtc: DateTimeOffset.UtcNow,
            UpdatePolicy: PluginUpdatePolicy.Automatic);

        RunSta(() =>
        {
            var card = new ExtensionsView.PluginCardItem(loaded);
            Assert.Equal("3.8.4", card.Plugin.DisplayVersion);
            Assert.Equal("v3.8.4", card.InstalledVersionBadge);
            Assert.Equal("Atualização disponível", card.Plugin.OperationalStateLabel);
            Assert.Equal("Auto-update: Ativo", card.AutoUpdateBadgeText);
            Assert.Contains("ianlucas/cs2-css-inventory-simulator", card.RepoSuffixText);
        });
    }

    [Fact]
    public void PluginImportAndVersionHistoryDialogs_InstantiateAndRenderCleanlyInSta()
    {
        RunSta(() =>
        {
            using var vm = new PanelViewModel();
            var http = new HttpClient(new StubHandler());
            var pluginSvc = new PluginManagerService(http);

            using var view = new ExtensionsView(
                vm,
                () => null,
                null,
                () => http,
                () => false,
                null,
                () => { });
            Assert.NotNull(view.FindName("ImportSmartBtn"));
            Assert.NotNull(view.FindName("CheckUpdatesAllBtn"));
            Assert.NotNull(view.FindName("PluginsList"));

            var importDlg = new PluginImportDialog(
                null,
                pluginSvc,
                () => [],
                null,
                "https://github.com/abnerfs/cs2-rockthevote.git",
                autoAnalyze: false);
            Assert.Equal("Importar plugin — GitHub ou ZIP local", importDlg.Title);
            importDlg.Close();

            var histPlugin = new InstalledPluginInfo(
                "css:rockthevote",
                "RockTheVote",
                "CounterStrikeSharp",
                "1.8.5",
                "abnerfs",
                "Map voting plugin",
                ["Metamod:Source", "CounterStrikeSharp"],
                PluginSourceKind.GitHubRelease,
                "abnerfs/cs2-rockthevote@v1.8.5",
                true,
                "C:\\temp\\rtv",
                false,
                null,
                PluginServerLoadState.Unknown,
                "Estado desconhecido",
                GitHubRepository: "abnerfs/cs2-rockthevote",
                InstalledRelease: "1.8.5",
                InternalDllVersion: "1.8.5",
                AssetUsed: "RockTheVote_v1.8.5.zip",
                PackageSha256: "abcdef0123456789",
                InstalledAtUtc: DateTimeOffset.UtcNow,
                VersionHistory: [
                    new PluginVersionHistoryEntry("1.8.4", "1.8.4", "RockTheVote_v1.8.4.zip", "1111222233334444", PluginSourceKind.GitHubRelease, "abnerfs/cs2-rockthevote@v1.8.4", DateTimeOffset.UtcNow.AddDays(-1))
                ]);

            var histDlg = new PluginVersionHistoryDialog(null, histPlugin);
            Assert.Equal("Detalhes e histórico · RockTheVote", histDlg.Title);
            histDlg.Close();
        });
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
