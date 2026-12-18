using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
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
    public void ExtensionsView_ExposesSummaryBadgesIntervalSelectorAndLoadingQueueLabels()
    {
        Directory.CreateDirectory(root);
        var install = new Installation(root, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
        install.PrepareRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(install.Executable)!);
        File.WriteAllText(install.Executable, "fake-cs2");

        var loadingPlugin = new InstalledPluginInfo(
            "css:rtv",
            "RockTheVote",
            "CounterStrikeSharp",
            "1.8.5",
            "abnerfs",
            "RTV",
            ["CounterStrikeSharp"],
            PluginSourceKind.GitHubRelease,
            "abnerfs/cs2-rockthevote",
            true,
            Path.Combine(root, "rtv"),
            false,
            null,
            PluginServerLoadState.Loading,
            "[#3:LOADING]: RockTheVote (1.8.5)",
            GitHubRepository: "abnerfs/cs2-rockthevote",
            InstalledRelease: "1.8.5",
            LatestAvailableVersion: "1.9.0",
            UpdatePolicy: PluginUpdatePolicy.Automatic);

        var awaitingPlugin = loadingPlugin with
        {
            Id = "css:await",
            Name = "WaitMod",
            ServerLoadState = PluginServerLoadState.ConfirmedLoaded,
            ActiveQueueState = PluginUpdateQueueState.AwaitingMaintenance,
            QueueStatusDetail = "Instância Lab 01 com 2 jogador(es)"
        };

        var quarantinedPlugin = loadingPlugin with
        {
            Id = "css:bad",
            Name = "BadPlugin",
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
                    vm,
                    () => install,
                    null,
                    () => http,
                    () => false,
                    null,
                    () => { },
                    pluginSvc,
                    fwSvc,
                    autoUpdate);

                var totalText = Assert.IsType<TextBlock>(view.FindName("SummaryTotalText"));
                Assert.Equal("PluginsSummaryTotal", System.Windows.Automation.AutomationProperties.GetAutomationId(totalText));
                var upToDateText = Assert.IsType<TextBlock>(view.FindName("SummaryUpToDateText"));
                Assert.Equal("PluginsSummaryUpToDate", System.Windows.Automation.AutomationProperties.GetAutomationId(upToDateText));
                var availableText = Assert.IsType<TextBlock>(view.FindName("SummaryAvailableText"));
                Assert.Equal("PluginsSummaryAvailable", System.Windows.Automation.AutomationProperties.GetAutomationId(availableText));
                var autoText = Assert.IsType<TextBlock>(view.FindName("SummaryAutoText"));
                Assert.Equal("PluginsSummaryAuto", System.Windows.Automation.AutomationProperties.GetAutomationId(autoText));
                var pendingText = Assert.IsType<TextBlock>(view.FindName("SummaryPendingText"));
                Assert.Equal("PluginsSummaryPending", System.Windows.Automation.AutomationProperties.GetAutomationId(pendingText));
                var failuresText = Assert.IsType<TextBlock>(view.FindName("SummaryFailuresText"));
                Assert.Equal("PluginsSummaryFailures", System.Windows.Automation.AutomationProperties.GetAutomationId(failuresText));
                var intervalCombo = Assert.IsType<ComboBox>(view.FindName("CheckIntervalCombo"));
                Assert.Equal("PluginCheckIntervalCombo", System.Windows.Automation.AutomationProperties.GetAutomationId(intervalCombo));
                var nextText = Assert.IsType<TextBlock>(view.FindName("NextCheckText"));
                Assert.Equal("PluginNextCheckText", System.Windows.Automation.AutomationProperties.GetAutomationId(nextText));
                var batchBtn = Assert.IsType<Button>(view.FindName("BatchUpdateBtn"));
                Assert.Equal("BatchUpdatePluginsBtn", System.Windows.Automation.AutomationProperties.GetAutomationId(batchBtn));
                var queueBtn = Assert.IsType<Button>(view.FindName("OpenQueueBtn"));
                Assert.Equal("OpenUpdateQueueBtn", System.Windows.Automation.AutomationProperties.GetAutomationId(queueBtn));

                var loadingCard = new ExtensionsView.PluginCardItem(loadingPlugin);
                Assert.Equal("A carregar", loadingCard.Plugin.OperationalStateLabel);
                Assert.Equal("A carregar no servidor", loadingCard.Plugin.ServerStateLabel);

                var awaitCard = new ExtensionsView.PluginCardItem(awaitingPlugin);
                Assert.Equal("Aguardando manutenção", awaitCard.Plugin.OperationalStateLabel);
                Assert.Contains("Aguardando manutenção", awaitCard.WarningOrDetail);

                var quarCard = new ExtensionsView.PluginCardItem(quarantinedPlugin);
                Assert.Contains("Quarentena:", quarCard.WarningOrDetail);

                var queueDlg = new PluginUpdateQueueDialog(null, autoUpdate, _ => Task.CompletedTask);
                Assert.Equal("Fila de atualizações, quarentena e histórico", queueDlg.Title);
                Assert.NotNull(FindByAutomationId(queueDlg, "PluginUpdateQueueList"));
                Assert.NotNull(FindByAutomationId(queueDlg, "PluginQuarantineList"));
                Assert.NotNull(FindByAutomationId(queueDlg, "PluginUpdateHistoryList"));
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
