using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.ViewModels;
using CS2Servers.Desktop.Views;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class Stage162PluginAutoUpdateUiTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage162-ui-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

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

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    [Fact]
    public void ExtensionsView_ExposesTabsQueueSettingsAndPreciseFailureQuarantineStates()
    {
        Directory.CreateDirectory(root);
        var install = new Installation(root, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
        install.PrepareRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(install.Executable)!);
        File.WriteAllText(install.Executable, "fake-cs2");

        var loadingPlugin = new InstalledPluginInfo(
            "css:rtv", "RockTheVote", "CounterStrikeSharp", "1.8.5", "abnerfs", "RTV",
            ["CounterStrikeSharp"], PluginSourceKind.GitHubRelease, "abnerfs/cs2-rockthevote",
            true, Path.Combine(root, "rtv"), false, null, PluginServerLoadState.Loading,
            "[#3:LOADING]: RockTheVote (1.8.5)",
            GitHubRepository: "abnerfs/cs2-rockthevote", InstalledRelease: "1.8.5",
            LatestAvailableVersion: "1.9.0", UpdatePolicy: PluginUpdatePolicy.Automatic);

        var awaitingPlugin = loadingPlugin with
        {
            Id = "css:await", Name = "WaitMod",
            ServerLoadState = PluginServerLoadState.ConfirmedLoaded,
            ActiveQueueState = PluginUpdateQueueState.AwaitingMaintenance,
            QueueStatusDetail = "Instância Lab 01 com 2 jogador(es)"
        };

        var quarantinedPlugin = loadingPlugin with
        {
            Id = "css:bad", Name = "BadPlugin",
            ServerLoadState = PluginServerLoadState.ConfirmedLoaded,
            IsQuarantined = true,
            QuarantineReason = "Falha na validação LOADED após atualização."
        };

        RunSta(() =>
        {
            using var vm = new PanelViewModel();
            var http = new HttpClient(new StubHandler());
            var fwSvc = new FrameworkManagerService(http);
            var pluginSvc = new PluginManagerService(http);
            var lifecycle = new InstanceLifecycleManager(() => install);
            using var recovery = new AutoRecoveryCoordinator(lifecycle, _ => null, () => true);
            var autoUpdate = new PluginAutoUpdateService(() => install, () => [], lifecycle, recovery, null, fwSvc, pluginSvc);
            try
            {
                using var view = new ExtensionsView(
                    vm, () => install, null, () => http, () => false, null, () => { },
                    pluginSvc, fwSvc, autoUpdate);

                Assert.IsType<RadioButton>(view.FindName("TabInstalledBtn"));
                Assert.IsType<RadioButton>(view.FindName("TabAvailableBtn"));
                Assert.IsType<RadioButton>(view.FindName("TabUpdatesBtn"));
                Assert.IsType<RadioButton>(view.FindName("TabHistoryBtn"));
                Assert.IsType<Button>(view.FindName("BatchUpdateBtn"));
                Assert.IsType<Button>(view.FindName("OpenQueueBtn"));
                Assert.IsType<Button>(view.FindName("OpenSettingsBtn"));

                var opBanner = Assert.IsType<Border>(view.FindName("ActiveOperationBanner"));
                Assert.Equal(Visibility.Collapsed, opBanner.Visibility);

                var loadingCard = new ExtensionComponentItem(loadingPlugin);
                Assert.Equal("A carregar no servidor", loadingCard.ServerLoadLabel);
                Assert.Equal("Atualização disponível", loadingCard.InstallStateLabel);

                var awaitCard = new ExtensionComponentItem(awaitingPlugin);
                Assert.Equal("Aguardando manutenção", awaitCard.InstallStateLabel);

                var quarCard = new ExtensionComponentItem(quarantinedPlugin);
                Assert.Equal("Falha · Quarentena", quarCard.InstallStateLabel);
                Assert.True(quarCard.HasFailure);
                Assert.True(quarCard.BelongsToUpdatesTab);

                view.LoadSnapshotForPresentation([], [loadingPlugin, awaitingPlugin, quarantinedPlugin], [
                    new ExtensionHistoryEntry(DateTimeOffset.UtcNow, "Instalação", "RockTheVote", "Concluída", "v1.8.5 instalada")
                ]);
                Assert.Equal("Instalados (3)", ((RadioButton)view.FindName("TabInstalledBtn")).Content);
                Assert.Equal("Disponíveis", ((RadioButton)view.FindName("TabAvailableBtn")).Content);
                Assert.Equal("Atualizações (3)", ((RadioButton)view.FindName("TabUpdatesBtn")).Content);
                Assert.Equal("Histórico (1)", ((RadioButton)view.FindName("TabHistoryBtn")).Content);

                var opHistory = new[]
                {
                    new ExtensionHistoryEntry(DateTimeOffset.UtcNow, "Instalação", "RockTheVote", "Concluída", "v1.8.5 instalada")
                };

                var queueDlg = new PluginUpdateQueueDialog(null, autoUpdate, _ => Task.CompletedTask, opHistory);
                Assert.Equal("Fila de atualizações, quarentena e histórico", queueDlg.Title);
                Assert.NotNull(FindByAutomationId(queueDlg, "PluginUpdateQueueList"));
                Assert.NotNull(FindByAutomationId(queueDlg, "PluginQuarantineList"));
                Assert.NotNull(FindByAutomationId(queueDlg, "PluginUpdateHistoryList"));
                Assert.NotNull(FindByAutomationId(queueDlg, "ExtHistoryList"));
                Assert.NotNull(FindByAutomationId(queueDlg, "ExtHistorySearchBox"));
                queueDlg.Close();
            }
            finally
            {
                autoUpdate.DisposeAsync().AsTask().GetAwaiter().GetResult();
                lifecycle.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    private static DependencyObject? FindByAutomationId(DependencyObject rootObj, string automationId)
    {
        if (System.Windows.Automation.AutomationProperties.GetAutomationId(rootObj) == automationId)
            return rootObj;

        foreach (object child in LogicalTreeHelper.GetChildren(rootObj))
        {
            if (child is DependencyObject depChild)
            {
                var found = FindByAutomationId(depChild, automationId);
                if (found is not null) return found;
            }
        }
        return null;
    }
}
