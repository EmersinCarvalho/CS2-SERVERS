using System.IO;
using System.Windows;
using System.Windows.Controls;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.Views;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class Stage163MaintenanceUiTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage163c-ui-" + Guid.NewGuid().ToString("N"));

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

    [Fact]
    public void AutomationsView_CentralDeManutencao_RendersQueueActiveProgressAndIndeterminateStates()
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
            try
            {
                orch.InitializeAndRecoverAsync().GetAwaiter().GetResult();
                orch.EnqueueAsync(new MaintenanceOperationRequest(
                    MaintenanceOperationKind.PluginUpdate,
                    MaintenanceOperationOrigin.Automatic,
                    "Atualizar InventorySimulator 3.8.4",
                    install.BaseDirectory,
                    ["lab-01"])).GetAwaiter().GetResult();

                using var view = new AutomationsView(
                    scheduler,
                    recovery,
                    lifecycle,
                    () => [("lab-01", "Laboratorio 01")],
                    () => true,
                    () => { },
                    orch);

                view.OnNavigatedTo();

                var tab = Assert.IsType<TabItem>(view.FindName("AutoTabMaintenance") ?? FindByAutomationId(view, "AutoTabMaintenance"));
                Assert.Equal("Central de manutenção", tab.Header);

                var pendingTxt = Assert.IsType<TextBlock>(view.FindName("MaintSummaryPendingText"));
                Assert.Equal("Pendentes: 1", pendingTxt.Text);

                var activeTitle = Assert.IsType<TextBlock>(view.FindName("MaintActiveTitleText"));
                Assert.Equal("Atualizar InventorySimulator 3.8.4", activeTitle.Text);

                var bar = Assert.IsType<ProgressBar>(view.FindName("MaintActiveProgressBar"));
                Assert.False(bar.IsIndeterminate);

                var opsList = Assert.IsType<ListBox>(view.FindName("MaintOperationsList"));
                Assert.Single(opsList.Items);
            }
            finally
            {
                orch.DisposeAsync().AsTask().GetAwaiter().GetResult();
                scheduler.DisposeAsync().AsTask().GetAwaiter().GetResult();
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
