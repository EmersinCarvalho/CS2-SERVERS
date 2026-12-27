using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CS2Servers.Desktop.Navigation;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class WindowStartupAndDpiTests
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

    [Theory]
    [InlineData(1920, 1032, false, 1651, 908)]   // 1080p @ 100% (spacious)
    [InlineData(2560, 1392, false, 1720, 1020)]  // 1440p @ 100% (capped at MaxAuto)
    [InlineData(2560, 1392, true, 1720, 1020)]   // 1440p @ 100% with StartMaximized
    [InlineData(1536, 816, true, 1413, 751)]     // 1080p @ 125% -> auto-maximized
    [InlineData(1280, 672, true, 1178, 618)]     // 1080p @ 150% -> auto-maximized
    [InlineData(1366, 728, true, 1257, 670)]     // Laptop 1366x768 -> auto-maximized
    [InlineData(2560, 1408, false, 1720, 1020)]  // 4K @ 150% (effective DIPs)
    [InlineData(800, 600, false, 800, 600)]      // Tiny 800x600 -> fitted, not forced maximized
    public void ComputeAdaptiveDefault_SizesAndCentersAcrossResolutions(
        double waW, double waH, bool expectedMax, double expectedW, double expectedH)
    {
        var wa = new Rect(0, 0, waW, waH);
        bool userStartMax = waW == 2560 && expectedMax;
        var resolved = UiPreferences.ComputeAdaptiveDefault(wa, startMaximizedPreference: userStartMax);

        Assert.Equal(expectedMax, resolved.IsMaximized);
        Assert.Equal(expectedW, resolved.Width);
        Assert.Equal(expectedH, resolved.Height);
        Assert.NotNull(resolved.Left);
        Assert.NotNull(resolved.Top);
        Assert.InRange(resolved.Left!.Value, wa.Left, wa.Right - resolved.Width);
        Assert.InRange(resolved.Top!.Value, wa.Top, wa.Bottom - resolved.Height);
        Assert.Equal(UiPreferences.CurrentLayoutVersion, resolved.LayoutVersion);
    }

    [Fact]
    public void ResolveStartupPlacement_UpgradesLegacy1280x760Default_AndPreservesPreferences()
    {
        var legacy = new UiPreferences(
            1280, 760,
            IsMaximized: false,
            IsSidebarCollapsed: true,
            IsRightPanelVisible: false,
            ActiveSection: NavSection.Extensions,
            DashboardViewMode: DashboardViewMode.List,
            DashboardStatusFilter: DashboardStatusFilter.Online,
            DashboardSortMode: DashboardSortMode.Players,
            Left: null, Top: null, StartMaximized: false, LayoutVersion: 0);

        var wa = new Rect(0, 0, 1920, 1032);
        var resolved = UiPreferences.ResolveStartupPlacement(legacy, [wa], wa);

        Assert.Equal(1651, resolved.Width);
        Assert.Equal(908, resolved.Height);
        Assert.True(resolved.IsSidebarCollapsed);
        Assert.False(resolved.IsRightPanelVisible);
        Assert.Equal(NavSection.Extensions, resolved.ActiveSection);
        Assert.Equal(DashboardViewMode.List, resolved.DashboardViewMode);
        Assert.Equal(DashboardStatusFilter.Online, resolved.DashboardStatusFilter);
        Assert.Equal(DashboardSortMode.Players, resolved.DashboardSortMode);
        Assert.Equal(UiPreferences.CurrentLayoutVersion, resolved.LayoutVersion);
    }

    [Fact]
    public void ResolveStartupPlacement_HandlesMultiMonitorAndUnpluggedOffScreenWindow()
    {
        var primary = new Rect(0, 0, 1920, 1032);
        var secondaryLeft = new Rect(-1920, 0, 1920, 1040);

        // Saved on connected secondary monitor -> stays on secondary monitor
        var onSecondary = new UiPreferences(
            1500, 900, false, false, true, NavSection.Dashboard,
            Left: -1800, Top: 60, StartMaximized: false, LayoutVersion: UiPreferences.CurrentLayoutVersion);
        var kept = UiPreferences.ResolveStartupPlacement(onSecondary, [primary, secondaryLeft], primary);
        Assert.Equal(-1800, kept.Left);
        Assert.Equal(60, kept.Top);
        Assert.Equal(1500, kept.Width);
        Assert.Equal(900, kept.Height);

        // Secondary monitor unplugged -> falls back safely onto active primary monitor
        var fallenBack = UiPreferences.ResolveStartupPlacement(onSecondary, [primary], primary);
        Assert.InRange(fallenBack.Left!.Value, primary.Left, primary.Right - fallenBack.Width);
        Assert.InRange(fallenBack.Top!.Value, primary.Top, primary.Bottom - fallenBack.Height);

        // Tiny off-screen window gets clamped to minimum supported size inside active monitor
        var tiny = new UiPreferences(
            400, 300, false, false, true, NavSection.Dashboard,
            Left: 5000, Top: 5000, StartMaximized: false, LayoutVersion: UiPreferences.CurrentLayoutVersion);
        var clampedTiny = UiPreferences.ResolveStartupPlacement(tiny, [primary], primary);
        Assert.Equal(800, clampedTiny.Width);
        Assert.Equal(600, clampedTiny.Height);
        Assert.InRange(clampedTiny.Left!.Value, primary.Left, primary.Right - clampedTiny.Width);
        Assert.InRange(clampedTiny.Top!.Value, primary.Top, primary.Bottom - clampedTiny.Height);
    }

    [Fact]
    public void ResolveStartupPlacement_RespectsStartMaximizedPreference()
    {
        var wa = new Rect(0, 0, 2560, 1392);
        var prefs = new UiPreferences(
            1600, 920, IsMaximized: false, IsSidebarCollapsed: false, IsRightPanelVisible: true,
            ActiveSection: NavSection.Dashboard, Left: 200, Top: 100, StartMaximized: true,
            LayoutVersion: UiPreferences.CurrentLayoutVersion);

        var resolved = UiPreferences.ResolveStartupPlacement(prefs, [wa], wa);
        Assert.True(resolved.IsMaximized);
        Assert.Equal(1600, resolved.Width);
        Assert.Equal(920, resolved.Height);
    }

    [Fact]
    public void AppManifest_DeclaresPerMonitorV2DpiAwareness()
    {
        string manifestPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "CS2Servers.Desktop", "app.manifest"));
        Assert.True(File.Exists(manifestPath), $"app.manifest not found at {manifestPath}");
        string xml = File.ReadAllText(manifestPath);
        Assert.Contains("PerMonitorV2", xml, StringComparison.Ordinal);
        Assert.Contains("true/pm", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void MainWindow_ResponsiveLayout_ShowsSingleRowKpisAndComfortableRightPanelOnWideScreens()
    {
        string tempProfile = Path.Combine(Path.GetTempPath(), "cs2v2-dpi-test-" + Guid.NewGuid().ToString("N"));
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
                        "ArrangePanel",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    var kpiGrid = Assert.IsType<UniformGrid>(win.FindName("DashboardKpiGrid"));
                    var rightCol = Assert.IsType<ColumnDefinition>(win.FindName("RightPanelColumn"));

                    // Wide desktop (1480x900) -> 4 KPIs in 1 row, right panel breathing room 296 DIP
                    win.WindowState = WindowState.Normal;
                    win.Width = 1480;
                    win.Height = 900;
                    win.Measure(new Size(1480, 900));
                    win.Arrange(new Rect(0, 0, 1480, 900));
                    win.UpdateLayout();
                    arrangePanel.Invoke(win, null);
                    Assert.Equal(4, kpiGrid.Columns);
                    Assert.Equal(296, rightCol.Width.Value);

                    // 1080p @ 150% (1280x672) -> still 4 KPIs in 1 row
                    win.Width = 1280;
                    win.Height = 672;
                    win.Measure(new Size(1280, 672));
                    win.Arrange(new Rect(0, 0, 1280, 672));
                    win.UpdateLayout();
                    arrangePanel.Invoke(win, null);
                    Assert.Equal(4, kpiGrid.Columns);
                    Assert.Equal(272, rightCol.Width.Value);

                    // Laptop / tiny widths -> valid column counts without throwing
                    foreach (var (w, h) in new[] { (1366.0, 728.0), (800.0, 600.0) })
                    {
                        win.Width = w;
                        win.Height = h;
                        win.Measure(new Size(w, h));
                        win.Arrange(new Rect(0, 0, w, h));
                        win.UpdateLayout();
                        arrangePanel.Invoke(win, null);
                        Assert.InRange(kpiGrid.Columns, 1, 4);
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
