using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using CS2Servers.Contracts;
using CS2Servers.Core;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Observation;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.ViewModels;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class SettingsGeneralRedesignTests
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
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject root)
    {
        foreach (object? child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject dep)
            {
                yield return dep;
                foreach (var d in LogicalDescendants(dep)) yield return d;
            }
        }
    }

    private static Button FindButtonByAutomationId(Window win, string id) =>
        LogicalDescendants((DependencyObject)win.Content).OfType<Button>().First(b => AutomationProperties.GetAutomationId(b) == id);

    [Fact]
    public void PanelViewModel_ExposesAccurateBadgesAndWorkerIpcChipState()
    {
        using var vm = new PanelViewModel();

        // Default demo mode
        Assert.True(vm.IsDemo);
        Assert.False(vm.IsProfileModeActive);
        Assert.False(vm.IsCatalogModeActive);
        Assert.Equal("Demonstração", vm.AccessModeBadgeText);
        Assert.False(vm.CanOpenSourceFolder);
        Assert.Equal($"v{AppMetadata.Version}", vm.AppVersionShortBadgeText);
        Assert.Equal(AppMetadata.Platform, vm.AppPlatformBadgeText);

        // Local mode (no Worker)
        Assert.False(vm.IsWorkerModeEnabled);
        Assert.False(vm.IsWorkerConnected);
        Assert.False(vm.IsWorkerIpcChipActive);
        Assert.Equal("Modo local (sem Worker)", vm.WorkerIpcChipText);

        // Editable profile mode
        string fakeProfile = Path.Combine(Path.GetTempPath(), "cs2v2-fake-profile", "instances.json");
        vm.AccessModeText = "Perfil V2 · editável";
        vm.ShowProfile(
            fakeProfile,
            [],
            id => InstanceRuntimeSnapshot.Initial(id),
            id => new InstanceObservationSnapshot(
                id, null, ObservationConfidence.Unknown,
                null, ObservationConfidence.Unknown,
                null, ObservationConfidence.Unknown,
                new PlayerCountObservation(null, 12, ObservationConfidence.Unknown, "Desconhecido")),
            p => new LocalConnectionInfo("127.0.0.1", p, $"127.0.0.1:{p}", $"connect 127.0.0.1:{p}", $"steam://connect/127.0.0.1:{p}", true),
            _ => false,
            _ => null);
        Assert.True(vm.IsProfileModeActive);
        Assert.Equal("Editável", vm.AccessModeBadgeText);
        Assert.True(vm.CanOpenSourceFolder);

        // CS2 base badges: unverified -> verified with build
        Assert.False(vm.HasCs2BaseBuildBadge);
        vm.Cs2BaseStatusBadgeText = "Base verificada";
        vm.Cs2BaseBuildBadgeText = "Build 27459479";
        vm.IsCs2BaseVerifiedState = true;
        Assert.True(vm.HasCs2BaseBuildBadge);

        // Worker connected -> offline
        var status = new WorkerStatusDto(
            true, AppMetadata.Version, IpcProtocol.CurrentVersion, 1234, 1, "sess", "USER", "S-1-5-21-1",
            "C:\\prof", "C:\\inst", "c:\\inst\\cs2", DateTimeOffset.UtcNow, 10, 0.2, 24.0, 30.0, 0, 0, false, null,
            DateTimeOffset.UtcNow, false, "Logon", []);
        vm.ApplyWorkerStatus(status, 2.0);
        Assert.True(vm.IsWorkerIpcChipActive);
        Assert.Equal("Worker IPC Ativo", vm.WorkerIpcChipText);

        vm.ApplyWorkerDisconnected("Worker offline");
        Assert.False(vm.IsWorkerIpcChipActive);
        Assert.Equal("Worker IPC Offline", vm.WorkerIpcChipText);
    }

    [Fact]
    public void TryResolveSafeDirectoryToOpen_ValidatesPathsAndRejectsUnsafeInputs()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cs2v2-safedir-" + Guid.NewGuid().ToString("N"));
        string filePath = Path.Combine(tempDir, "instances.json");
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(filePath, "{}");

        try
        {
            Assert.Null(MainWindow.TryResolveSafeDirectoryToOpen(null, true));
            Assert.Null(MainWindow.TryResolveSafeDirectoryToOpen("", true));
            Assert.Null(MainWindow.TryResolveSafeDirectoryToOpen("Demonstração", true));
            Assert.Null(MainWindow.TryResolveSafeDirectoryToOpen("relative\\folder", true));
            Assert.Null(MainWindow.TryResolveSafeDirectoryToOpen(@"\\server\share\cs2", true));
            Assert.Null(MainWindow.TryResolveSafeDirectoryToOpen(Path.Combine(tempDir, "missing-dir"), false));

            Assert.Equal(Path.GetFullPath(tempDir), MainWindow.TryResolveSafeDirectoryToOpen(tempDir, false));
            Assert.Equal(Path.GetFullPath(tempDir), MainWindow.TryResolveSafeDirectoryToOpen(filePath, true));
            Assert.Null(MainWindow.TryResolveSafeDirectoryToOpen(filePath, false));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void MainWindow_GeneralSection_LayoutShortcutAndSidebarTooltips_AcrossResolutions()
    {
        string tempProfile = Path.Combine(Path.GetTempPath(), "cs2v2-gen-ui-" + Guid.NewGuid().ToString("N"));
        string? prevDataDir = Environment.GetEnvironmentVariable("CS2SERVERS_V2_DATA_DIR");
        string? prevDisableWorker = Environment.GetEnvironmentVariable("CS2SERVERS_V2_DISABLE_WORKER");
        Directory.CreateDirectory(tempProfile);
        Environment.SetEnvironmentVariable("CS2SERVERS_V2_DATA_DIR", tempProfile);
        Environment.SetEnvironmentVariable("CS2SERVERS_V2_DISABLE_WORKER", "1");

        try
        {
            RunSta(() =>
            {
                var win = new MainWindow { ShowInTaskbar = false };
                try
                {
                    var arrangePanel = typeof(MainWindow).GetMethod(
                        "ArrangePanel", BindingFlags.Instance | BindingFlags.NonPublic)!;

                    // Structural check: 2 cards in SettingsCardsGrid, Identity card as full-width sibling
                    var grid = Assert.IsType<UniformGrid>(win.FindName("SettingsCardsGrid"));
                    var card1 = Assert.IsType<Border>(win.FindName("SettingsCardGeneral1"));
                    var card2 = Assert.IsType<Border>(win.FindName("SettingsCardGeneral2"));
                    var aboutCard = Assert.IsType<Border>(win.FindName("SettingsCardAboutInfo"));
                    var generalPanel = Assert.IsType<StackPanel>(win.FindName("SettingsGeneralPanel"));

                    Assert.Equal(2, grid.Children.Count);
                    Assert.Same(card1, grid.Children[0]);
                    Assert.Same(card2, grid.Children[1]);
                    Assert.Contains(aboutCard, generalPanel.Children.Cast<UIElement>());

                    // Search shortcut Ctrl+F badge hides when typing and returns when cleared
                    var searchBox = Assert.IsType<TextBox>(win.FindName("SettingsSearchBox"));
                    var shortcutBadge = Assert.IsType<Border>(win.FindName("SettingsSearchShortcutBadge"));
                    Assert.Equal(Visibility.Visible, shortcutBadge.Visibility);
                    searchBox.Text = "dpapi";
                    Assert.Equal(Visibility.Collapsed, shortcutBadge.Visibility);
                    searchBox.Text = "";
                    Assert.Equal(Visibility.Visible, shortcutBadge.Visibility);

                    // Populate visual tree before searching by AutomationId
                    win.WindowState = WindowState.Normal;
                    win.Width = 1480;
                    win.Height = 900;
                    win.Measure(new Size(1480, 900));
                    win.Arrange(new Rect(0, 0, 1480, 900));
                    win.UpdateLayout();

                    // All 10 left-sidebar nav buttons bind ToolTipService.IsEnabled to IsSidebarCollapsed
                    foreach (string navId in new[]
                    {
                        "NavSettingsBtn", "OpenAboutBtn", "NavDashboardBtn", "NavServersBtn",
                        "NavBaseCs2Btn", "OpenMapsBtn", "OpenExtensionsBtn", "OpenAutomationsBtn",
                        "OpenBackupsBtn", "OpenHistoryBtn"
                    })
                    {
                        var navBtn = FindButtonByAutomationId(win, navId);
                        Assert.Equal("IsSidebarCollapsed",
                            System.Windows.Data.BindingOperations.GetBinding(navBtn, ToolTipService.IsEnabledProperty)?.Path?.Path);
                    }

                    // Responsive matrix: 800x600, 1366x768, 1080p@100%/125%/150%, 1440p@100%
                    foreach (var (w, h, expectTwoCol) in new[]
                    {
                        (800.0, 600.0, false),
                        (1366.0, 768.0, true),
                        (1920.0, 1032.0, true),
                        (1536.0, 816.0, true),
                        (1280.0, 672.0, true),
                        (2560.0, 1392.0, true)
                    })
                    {
                        win.WindowState = WindowState.Normal;
                        win.Width = w;
                        win.Height = h;
                        win.Measure(new Size(w, h));
                        win.Arrange(new Rect(0, 0, w, h));
                        win.UpdateLayout();
                        arrangePanel.Invoke(win, null);

                        if (expectTwoCol)
                        {
                            Assert.Equal(2, grid.Columns);
                            Assert.Equal(new Thickness(0, 0, 6, 0), card1.Margin);
                            Assert.Equal(new Thickness(6, 0, 0, 0), card2.Margin);
                        }
                        else
                        {
                            Assert.Equal(1, grid.Columns);
                            Assert.Equal(new Thickness(0, 0, 0, 12), card1.Margin);
                            Assert.Equal(new Thickness(0), card2.Margin);
                        }

                        var vm = Assert.IsType<PanelViewModel>(win.DataContext);
                        Assert.Equal(w < 920, vm.IsSidebarCollapsed);
                    }
                }
                finally
                {
                    win.Close();
                }
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("CS2SERVERS_V2_DATA_DIR", prevDataDir);
            Environment.SetEnvironmentVariable("CS2SERVERS_V2_DISABLE_WORKER", prevDisableWorker);
            try { Directory.Delete(tempProfile, recursive: true); } catch { }
        }
    }
}
