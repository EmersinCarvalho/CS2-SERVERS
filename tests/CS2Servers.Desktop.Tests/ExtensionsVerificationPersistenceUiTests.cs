using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.Controls;
using CS2Servers.Desktop.ViewModels;
using CS2Servers.Desktop.Views;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class ExtensionsVerificationPersistenceUiTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(responder(request));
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

    private static void PumpTask(Task task)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static Installation SeedBase(string root, string mmVer, string cssVer)
    {
        var inst = new Installation(root);
        inst.PrepareRoot();
        string csgo = Path.Combine(inst.BaseDirectory, "game", "csgo");
        string addons = Path.Combine(csgo, "addons");
        Directory.CreateDirectory(Path.Combine(addons, "metamod", "bin", "win64"));
        Directory.CreateDirectory(Path.Combine(addons, "counterstrikesharp", "bin", "win64"));
        File.WriteAllBytes(Path.Combine(addons, "metamod", "bin", "win64", "metamod.2.cs2.dll"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(addons, "counterstrikesharp", "bin", "win64", "counterstrikesharp.dll"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(csgo, "gameinfo.gi"), "SearchPaths {\n Game csgo/addons/metamod\n Game csgo\n}\n");
        var state = new Dictionary<FrameworkKind, object>
        {
            [FrameworkKind.MetamodSource] = new { Version = mmVer, PluginApiVersion = 17, InstalledAtUtc = DateTimeOffset.UtcNow },
            [FrameworkKind.CounterStrikeSharp] = new { Version = cssVer, PluginApiVersion = 17, InstalledAtUtc = DateTimeOffset.UtcNow }
        };
        File.WriteAllText(Path.Combine(inst.Root, "extensions-state.json"), JsonSerializer.Serialize(state));
        return inst;
    }

    [Fact]
    public void ExtensionsView_PreservesVerifiedResultAcrossNavigationAndRestart_AndOverwritesOnFailure()
    {
        string baseA = Path.Combine(Path.GetTempPath(), "cs2v2-extui-a-" + Guid.NewGuid().ToString("N"));
        string baseB = Path.Combine(Path.GetTempPath(), "cs2v2-extui-b-" + Guid.NewGuid().ToString("N"));
        try
        {
            var instA = SeedBase(baseA, "2.0.0.1494", "v1.0.381");
            var instB = SeedBase(baseB, "2.0.0.1494", "v1.0.381");
            bool fail = false;
            var handler = new StubHttpHandler(req =>
            {
                if (fail) return new HttpResponseMessage(HttpStatusCode.BadGateway);
                string url = req.RequestUri?.ToString() ?? "";
                if (url.Contains("roflmuffin/CounterStrikeSharp/releases/latest", StringComparison.OrdinalIgnoreCase))
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"tag_name":"v1.0.381","draft":false,"prerelease":false,"assets":[{"name":"counterstrikesharp-with-runtime-windows-v1.0.381.zip","browser_download_url":"https://github.com/roflmuffin/CounterStrikeSharp/releases/download/v1.0.381/counterstrikesharp-with-runtime-windows-v1.0.381.zip"}]}""", Encoding.UTF8, "application/json")
                    };
                if (url.Contains("roflmuffin/CounterStrikeSharp/releases", StringComparison.OrdinalIgnoreCase))
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""[{"tag_name":"v1.0.381","draft":false,"prerelease":false,"assets":[{"name":"counterstrikesharp-with-runtime-windows-v1.0.381.zip","browser_download_url":"https://github.com/roflmuffin/CounterStrikeSharp/releases/download/v1.0.381/counterstrikesharp-with-runtime-windows-v1.0.381.zip"}]}]""", Encoding.UTF8, "application/json")
                    };
                if (url.Contains("alliedmodders/metamod-source/releases", StringComparison.OrdinalIgnoreCase))
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""[{"tag_name":"2.0.0.1494","draft":false,"prerelease":true,"assets":[{"name":"mmsource-2.0.0.1494-windows.zip","browser_download_url":"https://github.com/alliedmodders/metamod-source/releases/download/2.0.0.1494/mmsource-2.0.0.1494-windows.zip"}]}]""", Encoding.UTF8, "application/json")
                    };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var http = new HttpClient(handler);
            var activeInst = instA;

            RunSta(() =>
            {
                using var panel = new PanelViewModel();

                // Initial view: Não verificado
                var fw1 = new FrameworkManagerService(http);
                var v1 = new ExtensionsView(panel, () => activeInst, null, () => http, () => false, null, () => { }, sharedFrameworkService: fw1);
                PumpTask(v1.RefreshAllAsync());
                Assert.Equal("Não verificado", ((TextBlock)v1.FindName("StripMetamodState")).Text);
                Assert.Equal("Não verificado", ((TextBlock)v1.FindName("StripCssState")).Text);

                // Verify -> Atualizado (persisted)
                PumpTask(fw1.CheckAndPersistReleasesAsync(instA));
                PumpTask(v1.RefreshAllAsync());
                Assert.Equal("Atualizado", ((TextBlock)v1.FindName("StripMetamodState")).Text);
                Assert.Equal("Atualizado", ((TextBlock)v1.FindName("StripCssState")).Text);
                v1.Dispose();

                // Leave & return (new view + new service = simulated navigation & app restart) with ZERO extra HTTP calls!
                int reqCountAfterVerify = handler.RequestCount;
                var fw2 = new FrameworkManagerService(http);
                var v2 = new ExtensionsView(panel, () => activeInst, null, () => http, () => false, null, () => { }, sharedFrameworkService: fw2);
                PumpTask(v2.RefreshAllAsync());
                Assert.Equal(reqCountAfterVerify, handler.RequestCount);

                Assert.Equal("Atualizado", ((TextBlock)v2.FindName("StripMetamodState")).Text);
                Assert.Equal("Atualizado", ((TextBlock)v2.FindName("StripCssState")).Text);

                var list = (ListBox)v2.FindName("ComponentsList");
                var mmItem = list.Items.Cast<ExtensionComponentItem>().Single(i => i.Framework?.Kind == FrameworkKind.MetamodSource);
                var cssItem = list.Items.Cast<ExtensionComponentItem>().Single(i => i.Framework?.Kind == FrameworkKind.CounterStrikeSharp);
                Assert.Equal("Atualizado", mmItem.InstallStateLabel);
                Assert.Equal("Atualizado", cssItem.InstallStateLabel);
                Assert.NotEqual("Não verificado", mmItem.LastCheckedText);

                var detailDlg = new ExtensionDetailsDialog(null, mmItem);
                var detail = detailDlg.DetailPanel;
                Assert.Equal("Atualizado", ((TextBlock)detail.FindName("InstallStateText")).Text);
                Assert.NotEqual("Não verificado", ((TextBlock)detail.FindName("LastCheckedText")).Text);

                // Switching base resets state to Base B (Não verificado)
                activeInst = instB;
                PumpTask(v2.RefreshAllAsync());
                Assert.Equal("Não verificado", ((TextBlock)v2.FindName("StripMetamodState")).Text);

                // Switch back to Base A and fail a verification -> overwrites Atualizado with Falha na verificação across all 3 places
                activeInst = instA;
                fail = true;
                PumpTask(fw2.CheckAndPersistReleasesAsync(instA));
                PumpTask(v2.RefreshAllAsync());

                Assert.Equal("Falha na verificação", ((TextBlock)v2.FindName("StripMetamodState")).Text);
                Assert.Equal("Falha na verificação", ((TextBlock)v2.FindName("StripCssState")).Text);
                var mmFail = ((ListBox)v2.FindName("ComponentsList")).Items.Cast<ExtensionComponentItem>()
                    .Single(i => i.Framework?.Kind == FrameworkKind.MetamodSource);
                Assert.Equal("Falha na verificação", mmFail.InstallStateLabel);
                Assert.Contains("falhou", mmFail.LastCheckedText, StringComparison.OrdinalIgnoreCase);
                detail.Bind(mmFail);
                Assert.Equal("Falha na verificação", ((TextBlock)detail.FindName("InstallStateText")).Text);
                detailDlg.Close();
                v2.Dispose();
            });
        }
        finally
        {
            foreach (var d in new[] { baseA, baseB })
                if (Directory.Exists(d)) try { Directory.Delete(d, true); } catch { }
        }
    }
}
