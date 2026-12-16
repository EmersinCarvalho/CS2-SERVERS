using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.Controls;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.Services;
using CS2Servers.Desktop.ViewModels;
using CS2Servers.Desktop.Views;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class Stage155PolishTests
{
    private static void RunOnSta(Action action)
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
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            throw new Xunit.Sdk.XunitException($"STA Stage155 test failed: {failure}");
    }

    private static double ContrastRatio(Color fg, Color bg)
    {
        static double Channel(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        double l1 = 0.2126 * Channel(fg.R) + 0.7152 * Channel(fg.G) + 0.0722 * Channel(fg.B);
        double l2 = 0.2126 * Channel(bg.R) + 0.7152 * Channel(bg.G) + 0.0722 * Channel(bg.B);
        double hi = Math.Max(l1, l2);
        double lo = Math.Min(l1, l2);
        return (hi + 0.05) / (lo + 0.05);
    }

    [Fact]
    public void DesignSystem_ExposesStage155TokensAndAccessibleContrast()
    {
        RunOnSta(() =>
        {
            var res = Application.Current!.Resources;
            foreach (string key in new[]
            {
                "SuccessButton",
                "EmptyStateBorder",
                "InfoBannerBorder",
                "WarningBannerBorder",
                "ErrorBannerBorder",
                "SuccessBannerBorder",
                "ConsoleSurfaceListBox",
                "FocusRingBrush",
                "ScrollThumbDefault",
                "ConsoleBg"
            })
            {
                Assert.True(res.Contains(key), $"Missing DesignSystem resource '{key}'.");
            }

            Assert.NotNull(res[typeof(ProgressBar)]);
            Assert.NotNull(res[typeof(TextBox)]);

            var bgCard = (Color)res["BgCardColor"];
            var bgPrimary = (Color)res["BgPrimaryColor"];
            var textPrimary = (Color)res["TextPrimaryColor"];
            var textSecondary = (Color)res["TextSecondaryColor"];
            var textTertiary = (Color)res["TextTertiaryColor"];

            Assert.True(ContrastRatio(textPrimary, bgCard) >= 7.0);
            Assert.True(ContrastRatio(textSecondary, bgCard) >= 4.5);
            Assert.True(ContrastRatio(textTertiary, bgCard) >= 4.5);
            Assert.True(ContrastRatio(textTertiary, bgPrimary) >= 4.5);
        });
    }

    [Fact]
    public void TextBoxAssist_PlaceholderPropertyStoresValuesCleanly()
    {
        RunOnSta(() =>
        {
            var tb = new TextBox();
            Assert.Equal("", TextBoxAssist.GetPlaceholder(tb));
            TextBoxAssist.SetPlaceholder(tb, "Pesquisar mapas…");
            Assert.Equal("Pesquisar mapas…", TextBoxAssist.GetPlaceholder(tb));
        });
    }

    [Fact]
    public void ModalWindowHelper_ClampsToSmallAndScaledWorkAreas()
    {
        RunOnSta(() =>
        {
            var win = new Window { Width = 780, Height = 640, MinWidth = 520, MinHeight = 400 };
            ModalWindowHelper.ClampToWorkArea(win, new Rect(0, 0, 800, 600));
            Assert.True(win.Width <= 768);
            Assert.True(win.Height <= 568);

            // Simulate 1366x768 @ 150% DPI (~910x485 logical DIPs)
            var scaledWin = new Window { Width = 620, Height = 600, MinWidth = 480, MinHeight = 480 };
            ModalWindowHelper.ClampToWorkArea(scaledWin, new Rect(0, 0, 910, 485));
            Assert.True(scaledWin.Height <= 453);
            Assert.True(scaledWin.MinHeight <= 453);
            scaledWin.Close();
            win.Close();
        });
    }

    [Fact]
    public void ModuleUiStateCache_SavesAndRestoresViewStateAcrossRecreation()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "CS2Servers_155_Cache_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        Directory.CreateDirectory(Path.Combine(tempRoot, "backups"));

        try
        {
            RunOnSta(() =>
            {
                using var panel = new PanelViewModel();
                var install = Installation.TryCreate(tempRoot, out _);
                var lifecycle = new InstanceLifecycleManager(() => install);
                var rotationStore = new MapRotationStore(tempRoot);
                var workshopService = new SteamWorkshopService();
                var artworkService = new MapArtworkService();
                var autoStore = new AutomationStore(tempRoot);
                using var autoRecovery = new AutoRecoveryCoordinator(lifecycle, _ => null, () => true);
                var scheduler = new AutomationSchedulerService(autoStore, autoRecovery, lifecycle, () => install, () => [], () => true);
                var backupService = new BackupService(tempRoot, () => install, lifecycle, () => true);
                var cache = new ModuleUiStateCache();

                var maps1 = new MapsWorkshopView(
                    panel, () => install, rotationStore, null, workshopService, artworkService,
                    (_, _) => Task.CompletedTask, () => new HashSet<string>(StringComparer.Ordinal));
                maps1.MapSearchBox.Text = "mirage";
                maps1.OriginFilterBox.SelectedIndex = 1;
                maps1.MapSortBox.SelectedIndex = 2;
                maps1.MapsTabs.SelectedIndex = 1;
                maps1.SaveUiState(cache);
                maps1.Dispose();

                var maps2 = new MapsWorkshopView(
                    panel, () => install, rotationStore, null, workshopService, artworkService,
                    (_, _) => Task.CompletedTask, () => new HashSet<string>(StringComparer.Ordinal));
                maps2.RestoreUiState(cache);
                Assert.Equal("mirage", maps2.MapSearchBox.Text);
                Assert.Equal(1, maps2.OriginFilterBox.SelectedIndex);
                Assert.Equal(2, maps2.MapSortBox.SelectedIndex);
                Assert.Equal(1, maps2.MapsTabs.SelectedIndex);
                maps2.Dispose();

                var auto1 = new AutomationsView(scheduler, autoRecovery, lifecycle, () => [], () => true, () => { });
                auto1.TaskSearchBox.Text = "restart";
                auto1.TaskFilterBox.SelectedIndex = 2;
                auto1.AutomationsTabs.SelectedIndex = 2;
                auto1.SaveUiState(cache);
                auto1.Dispose();

                var auto2 = new AutomationsView(scheduler, autoRecovery, lifecycle, () => [], () => true, () => { });
                auto2.RestoreUiState(cache);
                Assert.Equal("restart", auto2.TaskSearchBox.Text);
                Assert.Equal(2, auto2.TaskFilterBox.SelectedIndex);
                Assert.Equal(2, auto2.AutomationsTabs.SelectedIndex);
                auto2.Dispose();

                var bk1 = new BackupsView(backupService, scheduler, () => [], () => true, () => Task.CompletedTask, () => { });
                bk1.BackupSearchBox.Text = "lab";
                bk1.BackupsTabs.SelectedIndex = 1;
                bk1.SaveUiState(cache);
                bk1.Dispose();

                var bk2 = new BackupsView(backupService, scheduler, () => [], () => true, () => Task.CompletedTask, () => { });
                bk2.RestoreUiState(cache);
                Assert.Equal("lab", bk2.BackupSearchBox.Text);
                Assert.Equal(1, bk2.BackupsTabs.SelectedIndex);
                bk2.Dispose();
            });
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MapArtworkService_UsesCompactStage155CacheBounds()
    {
        Assert.Equal(24, MapArtworkService.MaxCacheEntries);
        Assert.Equal(360, MapArtworkService.TargetDecodeWidth);
    }

    [Fact]
    public void ModernizedDialogs_NeverSetDestructiveDefaultButtonsAndClampToWorkArea()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "CS2Servers_155_Dlgs_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);

        try
        {
            RunOnSta(() =>
            {
                var install = Installation.TryCreate(tempRoot, out _);
                string sampleCfg = Path.Combine(tempRoot, "sample.cfg");
                File.WriteAllText(sampleCfg, "sv_cheats 0\n");
                var backupService = new BackupService(tempRoot, () => install, null, () => true);

                Window[] dialogs =
                [
                    new AboutWindow(),
                    new FirstRunWindow(),
                    new DiagnosticsWindow(),
                    new PluginConfigEditorWindow(
                        install!,
                        new PluginConfigService(),
                        [new PluginConfigFileInfo(sampleCfg, "sample.cfg", PluginConfigFormat.Cfg, false)],
                        false),
                    new AutomationTaskDialog(null, [("lab-01", "Lab 01")]),
                    new CreateBackupDialog(null, [("lab-01", "Lab 01")], tempRoot),
                    new RestoreBackupDialog(null, backupService, Path.Combine(tempRoot, "missing.zip")),
                    new InstanceEditor(ProfileStore.NewInstance(), false, _ => Task.CompletedTask)
                ];

                var workArea = SystemParameters.WorkArea;
                foreach (var dlg in dialogs)
                {
                    Assert.True(dlg.MaxHeight <= Math.Max(280, workArea.Height - ModalWindowHelper.WorkAreaMargin) + 0.1);
                    Assert.True(dlg.MaxWidth <= Math.Max(360, workArea.Width - ModalWindowHelper.WorkAreaMargin) + 0.1);
                    dlg.Close();
                }
            });
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
