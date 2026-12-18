using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Operations;
using CS2Servers.Core.Updates;
using CS2Servers.Desktop.ViewModels;
using CS2Servers.Desktop.Views;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class Stage164DUiTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage164d-ui-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    private sealed class DummyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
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

    [Fact]
    public void AutomationsView_ComponentUpdatesTab_RendersAllCardsAndNavigatesToMaintenanceCenter()
    {
        Directory.CreateDirectory(root);
        var install = new Installation(root, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
        install.PrepareRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(install.Executable)!);
        File.WriteAllText(install.Executable, "fake-cs2");

        RunSta(() =>
        {
            var lifecycle = new InstanceLifecycleManager(() => install);
            using var recovery = new AutoRecoveryCoordinator(lifecycle, _ => null, () => true);
            var scheduler = new AutomationSchedulerService(new AutomationStore(root), recovery, lifecycle, () => install, () => [], () => true);
            var orch = new MaintenanceOrchestratorService(root, () => install, () => [], lifecycle, recovery);
            using var http = new HttpClient(new DummyHandler());
            var fw = new FrameworkManagerService(http);
            var ws = new SteamWorkshopService(http);
            var coord = new CentralUpdateCoordinatorService(root, () => install, () => [], lifecycle, orch, fw, ws);

            try
            {
                orch.InitializeAndRecoverAsync().GetAwaiter().GetResult();
                coord.InitializeAsync().GetAwaiter().GetResult();

                using var view = new AutomationsView(
                    scheduler,
                    recovery,
                    lifecycle,
                    () => [("lab-01", "Lab 01")],
                    () => true,
                    () => { },
                    orch,
                    coord);

                view.OnNavigatedTo();

                var compTab = Assert.IsType<TabItem>(view.FindName("ComponentUpdatesTab"));
                Assert.Equal("Atualizações automáticas", compTab.Header);

                var monitored = Assert.IsType<TextBlock>(view.FindName("UpdSummaryMonitoredText"));
                Assert.Equal("Monitorizados: 7", monitored.Text);

                var list = Assert.IsType<ListBox>(view.FindName("ComponentUpdatesList"));
                Assert.Equal(7, list.Items.Count);

                view.SelectTab("AutoTabMaintenance");
                var tabs = Assert.IsType<TabControl>(view.FindName("AutomationsTabs"));
                var selectedTab = Assert.IsType<TabItem>(tabs.SelectedItem);
                Assert.Equal("Central de manutenção", selectedTab.Header);
            }
            finally
            {
                coord.DisposeAsync().AsTask().GetAwaiter().GetResult();
                orch.DisposeAsync().AsTask().GetAwaiter().GetResult();
                scheduler.DisposeAsync().AsTask().GetAwaiter().GetResult();
                lifecycle.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public void ComponentUpdatePolicyDialog_BlocksPinningForCs2BaseAndAllowsPinningForCss()
    {
        RunSta(() =>
        {
            var cs2Rec = ComponentUpdateRecord.CreateInitial(ManagedComponentKind.Cs2Base, "c:/lab", @"C:\lab");
            var cs2Dlg = new ComponentUpdatePolicyDialog(null, cs2Rec);
            var cs2PolicyCombo = Assert.IsType<ComboBox>(FindByAutomationId(cs2Dlg, "PolicyDialogPolicyCombo"));
            Assert.Equal(2, cs2PolicyCombo.Items.Count); // Only Manual & Automatic

            var cssRec = ComponentUpdateRecord.CreateInitial(ManagedComponentKind.CounterStrikeSharp, "c:/lab", @"C:\lab") with
            {
                InstalledVersion = "v1.0.381"
            };
            var cssDlg = new ComponentUpdatePolicyDialog(null, cssRec);
            var cssPolicyCombo = Assert.IsType<ComboBox>(FindByAutomationId(cssDlg, "PolicyDialogPolicyCombo"));
            Assert.Equal(3, cssPolicyCombo.Items.Count); // Manual, Automatic & Pinned
        });
    }

    [Fact]
    public void PanelViewModel_DashboardUpdateBindings_NeverDefaultToUpToDateAndReflectCoordinatorSummary()
    {
        var vm = new PanelViewModel();
        Assert.Equal("Não verificado", vm.UpdateCs2StatusText);
        Assert.Equal("Não verificado", vm.UpdateFrameworksStatusText);
        Assert.Equal("Não verificado", vm.UpdatePluginsStatusText);
        Assert.Equal("Não verificado", vm.UpdateWorkshopStatusText);
        Assert.False(vm.IsMaintenanceActive);

        vm.ApplyUpdateSummary(new DashboardUpdateSummary(
            "Disponível: 27500000",
            ComponentUpdateState.UpdateAvailable,
            "1 atualização(ões) disponível(eis)",
            ComponentUpdateState.UpdateAvailable,
            "Atualizado (3 instalado(s))",
            ComponentUpdateState.UpToDate,
            "4/4 itens atualizados",
            ComponentUpdateState.UpToDate,
            PendingUpdatesCount: 2,
            IsMaintenanceActive: true,
            ActiveMaintenanceText: "Manutenção em curso: Base CS2 (A aplicar)",
            HasPriorityAlert: true,
            PriorityAlertText: "Requer atenção",
            LastCheckedUtc: DateTimeOffset.UtcNow,
            LastCheckedDisplayText: "Última verificação: 19:30:00"));

        Assert.Equal("Disponível: 27500000", vm.UpdateCs2StatusText);
        Assert.Equal("2 atualização(ões) pendente(s)", vm.UpdatePendingSummaryText);
        Assert.True(vm.IsMaintenanceActive);
        Assert.Contains("Manutenção em curso", vm.ActiveMaintenanceStatusText);
        Assert.True(vm.HasUpdatePriorityAlert);
    }

    private static DependencyObject? FindByAutomationId(DependencyObject rootObj, string automationId)
    {
        if (System.Windows.Automation.AutomationProperties.GetAutomationId(rootObj) == automationId)
            return rootObj;

        foreach (object child in LogicalTreeHelper.GetChildren(rootObj))
        {
            if (child is DependencyObject dep)
            {
                var found = FindByAutomationId(dep, automationId);
                if (found is not null) return found;
            }
        }
        return null;
    }
}
