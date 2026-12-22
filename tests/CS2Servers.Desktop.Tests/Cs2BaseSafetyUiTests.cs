using System.IO;
using System.Windows;
using System.Windows.Controls;
using CS2Servers.Desktop.Views;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class Cs2BaseSafetyUiTests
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

                SynchronizationContext.SetSynchronizationContext(
                    new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));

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

    [Fact]
    public void Cs2BaseView_BlocksV1PathAndUnknownFiles_ShowingSafetyBanner()
    {
        RunSta(() =>
        {
            var view = new Cs2BaseView(() => null, () => { });
            var pathBox = Assert.IsType<TextBox>(view.FindName("PathBox"));
            var statusTitle = Assert.IsType<TextBlock>(view.FindName("StatusTitleText"));
            var statusSubtitle = Assert.IsType<TextBlock>(view.FindName("StatusSubtitleText"));
            var installState = Assert.IsType<TextBlock>(view.FindName("InstallStateText"));
            var exeBadgeText = Assert.IsType<TextBlock>(view.FindName("ExeBadgeText"));
            var banner = Assert.IsType<Border>(view.FindName("BaseSafetyBanner"));
            var bannerText = Assert.IsType<TextBlock>(view.FindName("BaseSafetyBannerText"));
            var startBtn = Assert.IsType<Button>(view.FindName("StartInstallBtn"));

            pathBox.Text = @"C:\CS2Manager\servidor";
            PumpTask(view.RefreshAsync());

            Assert.Equal("Caminho protegido", statusTitle.Text);
            Assert.Contains("bloqueadas", statusSubtitle.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("bloqueadas", installState.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Visibility.Visible, banner.Visibility);
            Assert.Contains("V1", bannerText.Text);
            Assert.False(startBtn.IsEnabled);

            string tempUnk = Path.Combine(Path.GetTempPath(), "cs2v2-ui-unk-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempUnk);
            try
            {
                File.WriteAllText(Path.Combine(tempUnk, "ficheiro-estranho.txt"), "x");
                pathBox.Text = tempUnk;
                PumpTask(view.RefreshAsync());

                Assert.Equal("Caminho protegido", statusTitle.Text);
                Assert.Contains("incerta", statusSubtitle.Text, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(Visibility.Visible, banner.Visibility);
                Assert.Contains("ficheiro-estranho.txt", bannerText.Text);
                Assert.False(startBtn.IsEnabled);

                // Even when valid CS2 files exist in an unmarked directory, status remains protected while file badge is secondary info.
                string exeDir = Path.Combine(tempUnk, "cs2-base", "game", "bin", "win64");
                string manifestDir = Path.Combine(tempUnk, "cs2-base", "steamapps");
                Directory.CreateDirectory(exeDir);
                Directory.CreateDirectory(manifestDir);
                File.WriteAllBytes(Path.Combine(exeDir, "cs2.exe"), [1, 2, 3, 4]);
                File.WriteAllText(Path.Combine(manifestDir, "appmanifest_730.acf"), "\"AppState\" { \"appid\" \"730\" \"buildid\" \"999999\" \"StateFlags\" \"4\" }");
                PumpTask(view.RefreshAsync());

                Assert.Equal("Caminho protegido", statusTitle.Text);
                Assert.Equal("Presente", exeBadgeText.Text);
                Assert.False(startBtn.IsEnabled);
            }
            finally
            {
                if (Directory.Exists(tempUnk)) Directory.Delete(tempUnk, true);
            }
        });
    }

    private static void PumpTask(Task task)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }
}
