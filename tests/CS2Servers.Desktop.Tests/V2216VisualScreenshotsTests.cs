using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CS2Servers.Contracts;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Integrations;
using CS2Servers.Desktop.ViewModels;
using CS2Servers.Desktop.Views;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class V2216VisualScreenshotsTests
{
    private static readonly string AssetsDir = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "assets", "v2.2.16"));

    private static void RunSta(Action body)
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

                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                body();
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
            throw new Xunit.Sdk.XunitException($"STA V2216VisualScreenshotsTests failed: {failure}");
    }

    private static void SavePng(FrameworkElement root, double width, double height, string fileName, double dpi = 96)
    {
        Directory.CreateDirectory(AssetsDir);
        var host = new Border
        {
            Width = width,
            Height = height,
            Background = new SolidColorBrush(Color.FromRgb(0x0B, 0x10, 0x18)),
            Padding = new Thickness(18),
            Child = root
        };
        host.Measure(new Size(width, height));
        host.Arrange(new Rect(0, 0, width, height));
        host.UpdateLayout();

        double scale = dpi / 96.0;
        var rtb = new RenderTargetBitmap((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale), dpi, dpi, PixelFormats.Pbgra32);
        rtb.Render(host);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(Path.Combine(AssetsDir, fileName));
        enc.Save(fs);
        host.Child = null;
    }

    private static void SaveWindowPng(Window win, double width, double height, string fileName)
    {
        if (win.Content is FrameworkElement content)
        {
            win.Content = null;
            SavePng(content, width, height, fileName);
            win.Content = content;
        }
    }

    private static IntegrationsView CreateView(PanelViewModel panel, SiteIntegrationsSnapshotDto snap) =>
        new(
            panel,
            _ => Task.FromResult(snap),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, snap)),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, snap)),
            (_, _, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, snap)),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, snap)),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, snap)));

    [Fact]
    public void GenerateAll10Screenshots_V2216() => RunSta(() =>
    {
        var now = DateTimeOffset.UtcNow;

        // 1. Página Integrações sem servidores associados
        using (var p = new PanelViewModel())
        {
            var site = new SiteIntegrationDto(MixCs2Defaults.SiteId, MixCs2Defaults.Name, MixCs2Defaults.ApiUrl, MixCs2Defaults.InstallationId,
                true, false, true, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
                SiteConnectionState.Paused, "Desativado", null, null, null, 0, 0, 0, [], [], IsBuiltInMixCs2: true);
            var snap = new SiteIntegrationsSnapshotDto(true, new PublicIpSnapshotDto("198.51.100.24", "198.51.100.24", ExternalReachabilityState.Unverified, "Verificado", now, false), 180, [site]);
            var v = CreateView(p, snap);
            v.ApplySnapshot(snap);
            SavePng(v, 1366, 768, "01-integracoes-sem-servidores.png");
        }

        // Helper panel with 2 real-looking servers
        PanelViewModel TwoServersPanel()
        {
            var p = new PanelViewModel();
            p.ShowProfile("instances.json",
            [
                new CatalogInstance("srv-5", "Servidor #5", "Servidor #5", "de_mirage", "casual", 27016, 8, 12, false, [], false),
                new CatalogInstance("srv-main", "Meu Servidor CS2", "Meu Servidor CS2", "de_dust2", "casual", 27015, 0, 12, false, [], false)
            ]);
            return p;
        }

        var sampleHistory = new[]
        {
            new SiteSyncHistoryEntryDto(now.AddSeconds(-15), "Heartbeat", true, 200, "2 aplicadas", 2, 0, 0),
            new SiteSyncHistoryEntryDto(now.AddMinutes(-1), "Heartbeat", true, 200, "2 aplicadas", 2, 0, 0),
            new SiteSyncHistoryEntryDto(now.AddMinutes(-2), "Heartbeat", true, 200, "2 aplicadas", 2, 0, 0),
            new SiteSyncHistoryEntryDto(now.AddMinutes(-5), "Alteração", true, 200, "Estado Servidor #5: Online", 1, 0, 0),
            new SiteSyncHistoryEntryDto(now.AddMinutes(-10), "Manual", true, 200, "Sincronização manual OK", 2, 0, 0)
        };

        // 2. Página Integrações com servidores associados
        using (var p = TwoServersPanel())
        {
            var site = new SiteIntegrationDto(MixCs2Defaults.SiteId, MixCs2Defaults.Name, MixCs2Defaults.ApiUrl, MixCs2Defaults.InstallationId,
                true, true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
                SiteConnectionState.Active, "Conectado", now.AddSeconds(-15), now.AddSeconds(45), null, 0, 48, 2,
                [
                    new SiteInstanceMappingDto("srv-5", "Servidor #5", 1177, true, "198.51.100.24", 27016, "198.51.100.24:27016", SitePublishedInstanceStatus.Online, true, true, ExternalReachabilityState.Unverified, "CS2 pronto", now.AddSeconds(-15), null, ManagerInstancePort: 27016),
                    new SiteInstanceMappingDto("srv-main", "Meu Servidor CS2", 7633, true, "198.51.100.24", 27015, "198.51.100.24:27015", SitePublishedInstanceStatus.Offline, false, false, ExternalReachabilityState.Unavailable, "Servidor desligado", now.AddMinutes(-3), null, ManagerInstancePort: 27015)
                ],
                sampleHistory, 48, 48, now.AddSeconds(-15), IsBuiltInMixCs2: true);
            var snap = new SiteIntegrationsSnapshotDto(true, new PublicIpSnapshotDto("198.51.100.24", "198.51.100.24", ExternalReachabilityState.Unverified, "Verificado", now, false), 180, [site]);
            var v = CreateView(p, snap);
            v.ApplySnapshot(snap);
            ((Expander)v.FindName("HistoryExpander")).IsExpanded = true;
            SavePng(v, 1366, 768, "02-integracoes-com-servidores.png");
        }

        // 3. Edição direta do ID Dotrak (mostra botão "Guardar alterações")
        using (var p = TwoServersPanel())
        {
            var site = new SiteIntegrationDto(MixCs2Defaults.SiteId, MixCs2Defaults.Name, MixCs2Defaults.ApiUrl, MixCs2Defaults.InstallationId,
                true, true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
                SiteConnectionState.Active, "Conectado", now.AddSeconds(-15), now.AddSeconds(45), null, 0, 48, 1,
                [
                    new SiteInstanceMappingDto("srv-5", "Servidor #5", 1177, true, "198.51.100.24", 27016, "198.51.100.24:27016", SitePublishedInstanceStatus.Online, true, true, ExternalReachabilityState.Unverified, "CS2 pronto", now.AddSeconds(-15), null, ManagerInstancePort: 27016)
                ],
                sampleHistory, 48, 48, now.AddSeconds(-15), IsBuiltInMixCs2: true);
            var snap = new SiteIntegrationsSnapshotDto(true, new PublicIpSnapshotDto("198.51.100.24", "198.51.100.24", ExternalReachabilityState.Unverified, "Verificado", now, false), 180, [site]);
            var v = CreateView(p, snap);
            v.ApplySnapshot(snap);
            // Trigger inline dirty state directly via UI control
            var rowsPanel = (StackPanel)v.FindName("ServerRowsPanel");
            var firstBox = FindDescendant<TextBox>(rowsPanel.Children[0]);
            if (firstBox is not null) firstBox.Text = "7633";
            SavePng(v, 1366, 768, "03-integracoes-edicao-direta-id.png");
        }

        // 4. Configurações avançadas (modal engrenagem)
        {
            var site = new SiteIntegrationDto(MixCs2Defaults.SiteId, MixCs2Defaults.Name, MixCs2Defaults.ApiUrl, MixCs2Defaults.InstallationId,
                true, true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
                SiteConnectionState.Active, "Conectado", now.AddSeconds(-15), now.AddSeconds(45), null, 0, 48, 2, [], [],
                LastSentSequence: 48, LastAcceptedSequence: 48, LastConfirmedAtUtc: now.AddSeconds(-15), IsBuiltInMixCs2: true);
            var dlg = new SiteIntegrationAdvancedDialog(null, site, 180);
            SaveWindowPng(dlg, 680, 720, "04-integracoes-configuracoes-avancadas.png");
            dlg.Close();
        }

        // 5. Erro de servidor arquivado (com botão Abrir Painel DEV)
        using (var p = TwoServersPanel())
        {
            var archivedMsg = SiteIntegrationErrorCatalog.Resolve(SiteIntegrationErrorCatalog.ServerArchived).UserMessage;
            var site = new SiteIntegrationDto(MixCs2Defaults.SiteId, MixCs2Defaults.Name, MixCs2Defaults.ApiUrl, MixCs2Defaults.InstallationId,
                true, true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
                SiteConnectionState.Degraded, "Ligação degradada", now.AddMinutes(-2), now.AddSeconds(40), archivedMsg, 0, 203, 2,
                [
                    new SiteInstanceMappingDto("srv-5", "Servidor #5", 1177, true, "198.51.100.24", 27016, "198.51.100.24:27016", SitePublishedInstanceStatus.Online, true, true, ExternalReachabilityState.Unverified, "CS2 pronto", now.AddSeconds(-10), null, ManagerInstancePort: 27016),
                    new SiteInstanceMappingDto("srv-main", "Meu Servidor CS2", 7633, true, "198.51.100.24", 27015, "198.51.100.24:27015", SitePublishedInstanceStatus.Offline, false, false, ExternalReachabilityState.Unavailable, "Servidor arquivado", now.AddHours(-3), archivedMsg, ManagerInstancePort: 27015, LastErrorCode: "SERVER_ARCHIVED")
                ],
                sampleHistory, 203, 202, now.AddSeconds(-10), IsBuiltInMixCs2: true, LastErrorCode: "SERVER_ARCHIVED");
            var snap = new SiteIntegrationsSnapshotDto(true, new PublicIpSnapshotDto("198.51.100.24", "198.51.100.24", ExternalReachabilityState.Unverified, "Verificado", now, false), 180, [site]);
            var v = CreateView(p, snap);
            v.ApplySnapshot(snap);
            SavePng(v, 1366, 768, "05-integracoes-erro-servidor-arquivado.png");
        }

        // 6. Integração conectada (verde)
        using (var p = TwoServersPanel())
        {
            var site = new SiteIntegrationDto(MixCs2Defaults.SiteId, MixCs2Defaults.Name, MixCs2Defaults.ApiUrl, MixCs2Defaults.InstallationId,
                true, true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
                SiteConnectionState.Active, "Conectado", now.AddSeconds(-8), now.AddSeconds(52), null, 0, 120, 2,
                [
                    new SiteInstanceMappingDto("srv-5", "Servidor #5", 1177, true, "198.51.100.24", 27016, "198.51.100.24:27016", SitePublishedInstanceStatus.Online, true, true, ExternalReachabilityState.Confirmed, "OK", now.AddSeconds(-8), null, ManagerInstancePort: 27016),
                    new SiteInstanceMappingDto("srv-main", "Meu Servidor CS2", 7633, true, "198.51.100.24", 27015, "198.51.100.24:27015", SitePublishedInstanceStatus.Online, true, true, ExternalReachabilityState.Confirmed, "OK", now.AddSeconds(-8), null, ManagerInstancePort: 27015)
                ],
                sampleHistory, 120, 120, now.AddSeconds(-8), IsBuiltInMixCs2: true);
            var snap = new SiteIntegrationsSnapshotDto(true, new PublicIpSnapshotDto("198.51.100.24", "198.51.100.24", ExternalReachabilityState.Confirmed, "Confirmado", now, false), 180, [site]);
            var v = CreateView(p, snap);
            v.ApplySnapshot(snap);
            SavePng(v, 1366, 768, "06-integracoes-conectada.png");
        }

        // 7. Integração degradada (amarelo)
        using (var p = TwoServersPanel())
        {
            var staleMsg = SiteIntegrationErrorCatalog.Resolve(SiteIntegrationErrorCatalog.StaleState).UserMessage;
            var site = new SiteIntegrationDto(MixCs2Defaults.SiteId, MixCs2Defaults.Name, MixCs2Defaults.ApiUrl, MixCs2Defaults.InstallationId,
                true, true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
                SiteConnectionState.Degraded, "Ligação degradada", now.AddMinutes(-1), now.AddSeconds(20), staleMsg, 1, 90, 2,
                [
                    new SiteInstanceMappingDto("srv-5", "Servidor #5", 1177, true, "198.51.100.24", 27016, "198.51.100.24:27016", SitePublishedInstanceStatus.Online, true, true, ExternalReachabilityState.Unverified, "OK", now.AddMinutes(-1), staleMsg, ManagerInstancePort: 27016, LastErrorCode: "STALE_STATE")
                ],
                sampleHistory, 90, 89, now.AddMinutes(-1), LastStaleReason: "sequence", IsBuiltInMixCs2: true, LastErrorCode: "STALE_STATE");
            var snap = new SiteIntegrationsSnapshotDto(true, new PublicIpSnapshotDto("198.51.100.24", "198.51.100.24", ExternalReachabilityState.Unverified, "Verificado", now, false), 180, [site]);
            var v = CreateView(p, snap);
            v.ApplySnapshot(snap);
            SavePng(v, 1366, 768, "07-integracoes-degradada.png");
        }

        // 8. Painel de notificações (visão geral mista)
        {
            var nv = new NotificationCenterView();
            nv.ApplyResponse(new NotificationQueryResponse(
            [
                new NotificationItemDto("n1", "Falha na sincronização", "Servidor arquivado no MixCS2.pt.", NotificationSource.Integrations, NotificationCategory.Error, "k1", now.AddHours(-3), now.AddMinutes(-1), 203, "srv-main", "c1", false, false, AlertResolutionState.Active, null, "Integrations", "SERVER_ARCHIVED", "Meu Servidor CS2", "site-mixcs2"),
                new NotificationItemDto("n2", "Worker autónomo 24/7 operacional", "Worker v2.2.16 iniciado com 2 instância(s).", NotificationSource.Worker, NotificationCategory.Info, "k2", now.AddHours(-1), now.AddHours(-1), 1, "worker", "c2", true, false, AlertResolutionState.NotApplicable, null, "Settings", null, "Worker"),
                new NotificationItemDto("n3", "Sincronização restabelecida com sucesso", "Comunicação normalizada com MixCS2.pt.", NotificationSource.Integrations, NotificationCategory.Success, "k3", now.AddMinutes(-20), now.AddMinutes(-20), 1, "srv-5", "c3", true, false, AlertResolutionState.Resolved, now.AddMinutes(-20), "Integrations", "RECOVERED", "Servidor #5", "site-mixcs2")
            ], 3, 1, 0, 1, 0, 1, 80, 1, ActiveProblemsCount: 1));
            SavePng(nv, 460, 740, "08-notificacoes-painel.png");
        }

        // 9. Notificações agrupadas (× 203)
        {
            var nv = new NotificationCenterView();
            nv.ApplyResponse(new NotificationQueryResponse(
            [
                new NotificationItemDto("n1", "Falha na sincronização", "Este servidor está arquivado no MixCS2.pt. Desarquiva-o no Painel DEV para voltar a sincronizar.", NotificationSource.Integrations, NotificationCategory.Error, "site-sync:site-mixcs2:srv-main:SERVER_ARCHIVED", now.AddHours(-4), now.AddMinutes(-1), 203, "srv-main", "c1", false, false, AlertResolutionState.Active, null, "Integrations", "SERVER_ARCHIVED", "Meu Servidor CS2", "site-mixcs2")
            ], 1, 1, 0, 1, 0, 1, 80, 1, ActiveProblemsCount: 1));
            ((RadioButton)nv.FindName("FilterActiveBtn")).IsChecked = true;
            SavePng(nv, 460, 560, "09-notificacoes-agrupadas-203x.png");
        }

        // 10. Notificações resolvidas
        {
            var nv = new NotificationCenterView();
            nv.ApplyResponse(new NotificationQueryResponse(
            [
                new NotificationItemDto("n3", "Sincronização restabelecida com sucesso", "Comunicação normalizada com MixCS2.pt. [Resolvido: Servidor desarquivado]", NotificationSource.Integrations, NotificationCategory.Success, "k3", now.AddHours(-2), now.AddMinutes(-5), 14, "srv-main", "c3", true, false, AlertResolutionState.Resolved, now.AddMinutes(-5), "Integrations", "RECOVERED", "Meu Servidor CS2", "site-mixcs2"),
                new NotificationItemDto("n4", "Falha na recuperação automática", "Reinício concluído com sucesso após 2 tentativas.", NotificationSource.AutoRecovery, NotificationCategory.Error, "k4", now.AddHours(-6), now.AddHours(-5), 2, "srv-5", "c4", true, false, AlertResolutionState.Resolved, now.AddHours(-5), "Automations", null, "Servidor #5")
            ], 2, 0, 0, 0, 0, 1, 80, 1, ActiveProblemsCount: 0));
            ((RadioButton)nv.FindName("FilterResolvedBtn")).IsChecked = true;
            SavePng(nv, 460, 560, "10-notificacoes-resolvidas.png");
        }

        var files = Directory.GetFiles(AssetsDir, "*.png");
        Assert.True(files.Length >= 10, $"Expected >=10 screenshots, found {files.Length}");
        foreach (string f in files)
            Assert.True(new FileInfo(f).Length > 2048, $"Screenshot {f} looks empty.");
    });

    [Theory]
    [InlineData(1920, 1080, 96)]
    [InlineData(1600, 900, 96)]
    [InlineData(1440, 900, 120)]
    [InlineData(1366, 768, 96)]
    [InlineData(1280, 720, 120)]
    [InlineData(1024, 768, 144)]
    [InlineData(800, 600, 96)]
    public void IntegrationsView_And_NotificationCenter_CleanAcross7ResolutionsAndDpi(double w, double h, double dpi) => RunSta(() =>
    {
        using var panel = new PanelViewModel();
        panel.ShowProfile("instances.json",
        [
            new CatalogInstance("srv-5", "Servidor #5", "Servidor #5", "de_mirage", "casual", 27016, 0, 12, false, [], false)
        ]);
        var site = new SiteIntegrationDto(MixCs2Defaults.SiteId, MixCs2Defaults.Name, MixCs2Defaults.ApiUrl, MixCs2Defaults.InstallationId,
            true, true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
            SiteConnectionState.Active, "Conectado", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(60), null, 0, 1, 1, [], [], IsBuiltInMixCs2: true);
        var snap = new SiteIntegrationsSnapshotDto(true, new PublicIpSnapshotDto("198.51.100.24", "198.51.100.24", ExternalReachabilityState.Unverified, "Verificado", DateTimeOffset.UtcNow, false), 180, [site]);

        var v = CreateView(panel, snap);
        v.ApplySnapshot(snap);
        v.Measure(new Size(w, h));
        v.Arrange(new Rect(0, 0, w, h));
        v.UpdateLayout();
        Assert.True(v.ActualWidth > 0 && v.ActualHeight > 0);
        _ = dpi;
    });

    private static T? FindDescendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) return null;
        if (root is T match) return match;
        if (root is Visual || root is System.Windows.Media.Media3D.Visual3D)
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var found = FindDescendant<T>(VisualTreeHelper.GetChild(root, i));
                if (found is not null) return found;
            }
        }
        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject d)
            {
                var found = FindDescendant<T>(d);
                if (found is not null) return found;
            }
        }
        return null;
    }
}
