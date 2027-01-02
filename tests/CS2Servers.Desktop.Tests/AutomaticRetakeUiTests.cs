using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CS2Servers.Contracts;
using CS2Servers.Desktop.ViewModels;
using CS2Servers.Desktop.Views;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class AutomaticRetakeUiTests
{
    private static readonly string AssetsDir = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "assets", "retake-automatico"));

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
            throw new Xunit.Sdk.XunitException($"STA AutomaticRetakeUiTests failed: {failure}");
    }

    private static void SavePng(FrameworkElement root, double width, double height, string fileName)
    {
        Directory.CreateDirectory(AssetsDir);
        var host = new Border
        {
            Width = width,
            Height = height,
            Background = new SolidColorBrush(Color.FromRgb(0x0B, 0x10, 0x18)),
            Padding = new Thickness(16),
            Child = root
        };
        host.Measure(new Size(width, height));
        host.Arrange(new Rect(0, 0, width, height));
        host.UpdateLayout();

        var rtb = new RenderTargetBitmap((int)Math.Ceiling(width), (int)Math.Ceiling(height), 96, 96, PixelFormats.Pbgra32);
        rtb.Render(host);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(Path.Combine(AssetsDir, fileName));
        enc.Save(fs);
        host.Child = null;
    }

    private static void SaveWindowPng(Window win, double width, double height, string fileName)
    {
        Directory.CreateDirectory(AssetsDir);
        if (win.Content is FrameworkElement content)
        {
            win.Content = null;
            SavePng(content, width, height, fileName);
            win.Content = content;
        }
    }

    private static SiteIntegrationDto BuildSampleSite(params (string Id, string Name, int DotrakId, int Port)[] servers) =>
        new(
            Id: "site-dotrak",
            Name: "Dotrak",
            ApiUrl: "https://api.mixcs2.pt/api/integrations/cs2-servers/sync",
            InstallationId: "node-pt-01",
            HasCredential: true,
            Enabled: true,
            IsPaused: false,
            HealthRule: SitePublishHealthRule.RequireCs2ReadyAndPublicIp,
            HeartbeatIntervalSeconds: 60,
            ConnectionState: SiteConnectionState.Active,
            ConnectionStatusLabel: "Ativo",
            LastSyncAtUtc: DateTimeOffset.UtcNow.AddSeconds(-12),
            NextSyncAtUtc: DateTimeOffset.UtcNow.AddSeconds(48),
            LastError: null,
            ConsecutiveFailures: 0,
            LastSequence: 120,
            PublishedInstancesCount: servers.Length,
            Mappings: servers.Select(s => new SiteInstanceMappingDto(
                s.Id, s.Name, s.DotrakId, true, "198.51.100.24", s.Port, $"198.51.100.24:{s.Port}",
                SitePublishedInstanceStatus.Online, true, true, ExternalReachabilityState.Unverified,
                "CS2 pronto", DateTimeOffset.UtcNow, null, ManagerInstancePort: s.Port, RequiresIdMigration: false)).ToArray(),
            History:
            [
                new SiteSyncHistoryEntryDto(DateTimeOffset.UtcNow.AddMinutes(-1), "Heartbeat", true, 200, "2 aplicadas", 2, 0, 0)
            ]);

    private static AutomaticRetakeInstanceStatusDto BuildRetakeStatus(
        string id,
        string name,
        int dotrakId,
        AutomaticRetakeAutomationState state,
        RetakeRuntimeProfileKind profile,
        bool? bricsLoaded,
        int? roomId,
        int? players,
        int? captains,
        bool captainsSelected,
        string badge,
        RetakeBadgeTone tone,
        string headline,
        string subline,
        bool matchActive = false,
        string? error = null) =>
        new(
            id, name, "site-dotrak", dotrakId, true, false, state, profile, profile,
            bricsLoaded, roomId, players, 10, captains, captainsSelected,
            roomId.HasValue ? "escolhendo_times" : "livre", matchActive, !matchActive && !roomId.HasValue, true,
            DateTimeOffset.UtcNow.AddSeconds(-3), DateTimeOffset.UtcNow.AddSeconds(5), DateTimeOffset.UtcNow.AddMinutes(-4),
            11.4, 0, 0, error, profile.ToString(), badge, tone, headline, subline);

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
    public void SiteIntegrationDialog_And_RetakeDialogs_RenderAllStates_AndSave12Screenshots() => RunSta(() =>
    {
        using var panel = new PanelViewModel();
        var site = BuildSampleSite(("srv-1", "MIX Portugal #1", 1177, 27115), ("srv-2", "MIX Portugal #2", 4976, 27125));
        var siteSnap = new SiteIntegrationsSnapshotDto(
            true,
            new PublicIpSnapshotDto("198.51.100.24", "198.51.100.24", ExternalReachabilityState.Unverified, "Verificado", DateTimeOffset.UtcNow, false),
            180,
            [site]);

        var history = new[]
        {
            new RetakeTransitionHistoryEntryDto("1", DateTimeOffset.UtcNow.AddMinutes(-2), "srv-1", "MIX Portugal #1", 1177, 741, RetakeRuntimeProfileKind.Retake, RetakeRuntimeProfileKind.CasualMix, "BricsPlugin confirmado", "Dois capitães confirmados na sala #741", "Concluído", true, 12.1),
            new RetakeTransitionHistoryEntryDto("2", DateTimeOffset.UtcNow.AddMinutes(-18), "srv-2", "MIX Portugal #2", 4976, 738, RetakeRuntimeProfileKind.CasualMix, RetakeRuntimeProfileKind.Retake, "Entrada em Retake", "Sala encerrada e libertação confirmada", "Concluído", true, 10.6),
            new RetakeTransitionHistoryEntryDto("3", DateTimeOffset.UtcNow.AddMinutes(-35), "srv-1", "MIX Portugal #1", 1177, 735, RetakeRuntimeProfileKind.Retake, RetakeRuntimeProfileKind.Retake, "Falha de comunicação", "Timeout ao consultar API do Dotrak (modo atual preservado)", "Aviso", false)
        };

        void CaptureState(string fileName, AutomaticRetakeInstanceStatusDto s1, AutomaticRetakeInstanceStatusDto s2, double w = 1366, double h = 768)
        {
            var view = CreateView(panel, siteSnap);
            view.ApplyResponsiveLayout(w, h);
            view.ApplySnapshot(siteSnap);
            view.ApplyRetakeSnapshot(new AutomaticRetakeSnapshotDto(true, true, "OK · 2 servidores monitorizados", [], [s1, s2], history, DateTimeOffset.UtcNow));
            SavePng(view, w, h, fileName);
        }

        // 1. Retake active (Green)
        CaptureState("01-integracoes-retake-ativo.png",
            BuildRetakeStatus("srv-1", "MIX Portugal #1", 1177, AutomaticRetakeAutomationState.RetakeRunning, RetakeRuntimeProfileKind.Retake, false, null, 0, 0, false, "RETAKE", RetakeBadgeTone.Green, "RETAKE", "Servidor livre"),
            BuildRetakeStatus("srv-2", "MIX Portugal #2", 4976, AutomaticRetakeAutomationState.RetakeRunning, RetakeRuntimeProfileKind.Retake, false, null, 0, 0, false, "RETAKE", RetakeBadgeTone.Green, "RETAKE", "Servidor livre"));

        // 2. Waiting for players (Green)
        CaptureState("02-integracoes-aguardando-jogadores.png",
            BuildRetakeStatus("srv-1", "MIX Portugal #1", 1177, AutomaticRetakeAutomationState.WaitingForPlayers, RetakeRuntimeProfileKind.Retake, false, 740, 6, 0, false, "RETAKE", RetakeBadgeTone.Green, "RETAKE", "Sala #740 · 6/10 jogadores"),
            BuildRetakeStatus("srv-2", "MIX Portugal #2", 4976, AutomaticRetakeAutomationState.RetakeRunning, RetakeRuntimeProfileKind.Retake, false, null, 0, 0, false, "RETAKE", RetakeBadgeTone.Green, "RETAKE", "Servidor livre"));

        // 3. Waiting for captains 10/10 (Yellow)
        CaptureState("03-integracoes-aguardando-capitaes.png",
            BuildRetakeStatus("srv-1", "MIX Portugal #1", 1177, AutomaticRetakeAutomationState.WaitingForCaptains, RetakeRuntimeProfileKind.Retake, false, 741, 10, 1, false, "RESERVADO", RetakeBadgeTone.Yellow, "RETAKE", "Sala #741 · 10/10 jogadores · Aguardando capitães · 1/2"),
            BuildRetakeStatus("srv-2", "MIX Portugal #2", 4976, AutomaticRetakeAutomationState.RetakeRunning, RetakeRuntimeProfileKind.Retake, false, null, 0, 0, false, "RETAKE", RetakeBadgeTone.Green, "RETAKE", "Servidor livre"));

        // 4. Restarting / Preparing MIX (Orange)
        CaptureState("04-integracoes-a-preparar-mix.png",
            BuildRetakeStatus("srv-1", "MIX Portugal #1", 1177, AutomaticRetakeAutomationState.StartingCasual, RetakeRuntimeProfileKind.Retake, false, 741, 10, 2, true, "A REINICIAR", RetakeBadgeTone.Orange, "A REINICIAR", "A carregar perfil Casual"),
            BuildRetakeStatus("srv-2", "MIX Portugal #2", 4976, AutomaticRetakeAutomationState.RetakeRunning, RetakeRuntimeProfileKind.Retake, false, null, 0, 0, false, "RETAKE", RetakeBadgeTone.Green, "RETAKE", "Servidor livre"));

        // 5. Casual active with BricsPlugin (Blue)
        CaptureState("05-integracoes-casual-ativo.png",
            BuildRetakeStatus("srv-1", "MIX Portugal #1", 1177, AutomaticRetakeAutomationState.CasualRunning, RetakeRuntimeProfileKind.CasualMix, true, 741, 10, 2, true, "CASUAL", RetakeBadgeTone.Blue, "CASUAL", "Brics ativo · Escolha das equipas"),
            BuildRetakeStatus("srv-2", "MIX Portugal #2", 4976, AutomaticRetakeAutomationState.RetakeRunning, RetakeRuntimeProfileKind.Retake, false, null, 0, 0, false, "RETAKE", RetakeBadgeTone.Green, "RETAKE", "Servidor livre"));

        // 6. Match active (Purple)
        CaptureState("06-integracoes-partida-em-andamento.png",
            BuildRetakeStatus("srv-1", "MIX Portugal #1", 1177, AutomaticRetakeAutomationState.MatchActive, RetakeRuntimeProfileKind.CasualMix, true, 741, 10, 2, true, "PARTIDA", RetakeBadgeTone.Purple, "MIX", "Partida em andamento", matchActive: true),
            BuildRetakeStatus("srv-2", "MIX Portugal #2", 4976, AutomaticRetakeAutomationState.RetakeRunning, RetakeRuntimeProfileKind.Retake, false, null, 0, 0, false, "RETAKE", RetakeBadgeTone.Green, "RETAKE", "Servidor livre"));

        // 7. Returning to Retake (Orange)
        CaptureState("07-integracoes-a-restaurar-retake.png",
            BuildRetakeStatus("srv-1", "MIX Portugal #1", 1177, AutomaticRetakeAutomationState.WaitingRetake, RetakeRuntimeProfileKind.CasualMix, true, null, 0, 0, false, "A RESTAURAR", RetakeBadgeTone.Orange, "A RESTAURAR", "Regresso ao Retake em 30 segundos"),
            BuildRetakeStatus("srv-2", "MIX Portugal #2", 4976, AutomaticRetakeAutomationState.RetakeRunning, RetakeRuntimeProfileKind.Retake, false, null, 0, 0, false, "RETAKE", RetakeBadgeTone.Green, "RETAKE", "Servidor livre"));

        // 8. API Error / Connection Lost (Red)
        CaptureState("08-integracoes-erro-api.png",
            BuildRetakeStatus("srv-1", "MIX Portugal #1", 1177, AutomaticRetakeAutomationState.ConnectionLost, RetakeRuntimeProfileKind.CasualMix, true, 741, 10, 2, true, "ERRO", RetakeBadgeTone.Red, "LIGAÇÃO DEGRADADA", "Timeout ao consultar API do Dotrak", error: "Timeout"),
            BuildRetakeStatus("srv-2", "MIX Portugal #2", 4976, AutomaticRetakeAutomationState.RetakeRunning, RetakeRuntimeProfileKind.Retake, false, null, 0, 0, false, "RETAKE", RetakeBadgeTone.Green, "RETAKE", "Servidor livre"));

        // 9. SiteIntegrationDialog 3-column modal (scroll to bottom so the 3-column table is clearly visible)
        var siteDlg = new SiteIntegrationDialog(
            owner: null,
            availableInstances:
            [
                new IntegrationInstanceOption("srv-1", "MIX Portugal #1", 27115),
                new IntegrationInstanceOption("srv-2", "MIX Portugal #2", 27125)
            ],
            existing: site,
            existingRetakeConfigs:
            [
                AutomaticRetakeInstanceConfigDto.DefaultFor("srv-1") with { Enabled = true },
                AutomaticRetakeInstanceConfigDto.DefaultFor("srv-2") with { Enabled = false }
            ],
            availableMaps: ["de_mirage", "de_dust2", "de_inferno"],
            validateRetakeCallback: (cfg, _) => new RetakeValidationResultDto(true, [], [], "Configuração válida."));
        var siteScroll = FindDescendant<ScrollViewer>(siteDlg.Content as DependencyObject);
        if (siteScroll is not null)
        {
            siteDlg.Measure(new Size(780, 960));
            siteDlg.Arrange(new Rect(0, 0, 780, 960));
            siteDlg.UpdateLayout();
            siteScroll.ScrollToEnd();
        }
        SaveWindowPng(siteDlg, 780, 720, "09-modal-dotrak-3-colunas.png");
        siteDlg.Close();

        // 10. RetakeInstanceConfigDialog (main view)
        var cfgDlg = new RetakeInstanceConfigDialog(
            owner: null,
            instanceId: "srv-1",
            instanceName: "MIX Portugal #1",
            integrationId: 1177,
            initialConfig: AutomaticRetakeInstanceConfigDto.DefaultFor("srv-1") with { Enabled = true },
            availableMaps: ["de_mirage", "de_dust2", "de_inferno", "de_ancient"],
            validateCallback: _ => new RetakeValidationResultDto(true, [], [], "Pronto para ativar."));
        SaveWindowPng(cfgDlg, 700, 720, "10-modal-config-retake.png");

        // 11. RetakeInstanceConfigDialog (advanced expanded, scrolled to show all advanced fields + summary)
        var expander = FindDescendant<Expander>(cfgDlg.Content as DependencyObject);
        Assert.NotNull(expander);
        expander!.IsExpanded = true;
        var cfgScroll = FindDescendant<ScrollViewer>(cfgDlg.Content as DependencyObject);
        if (cfgScroll is not null)
        {
            cfgScroll.ScrollToEnd();
        }
        SaveWindowPng(cfgDlg, 700, 760, "11-modal-config-retake-avancado.png");
        cfgDlg.Close();

        // 12. RetakeHistoryDialog + responsive 800x600 verification
        var histDlg = new RetakeHistoryDialog(null, "MIX Portugal #1", history);
        SaveWindowPng(histDlg, 860, 540, "12-modal-historico-retake.png");
        histDlg.Close();

        // Verify all 12 screenshots exist and are non-empty
        var files = Directory.GetFiles(AssetsDir, "*.png");
        Assert.True(files.Length >= 12, $"Expected >=12 screenshots, found {files.Length}");
        foreach (string f in files)
            Assert.True(new FileInfo(f).Length > 2048, $"Screenshot {f} looks empty.");
    });

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(1600, 900)]
    [InlineData(1440, 900)]
    [InlineData(1366, 768)]
    [InlineData(1280, 720)]
    [InlineData(1024, 768)]
    [InlineData(800, 600)]
    public void IntegrationsView_WithRetakeStatus_MeasuresAndArrangesCleanlyAcross7Resolutions(double w, double h) => RunSta(() =>
    {
        using var panel = new PanelViewModel();
        var site = BuildSampleSite(("srv-1", "MIX Portugal #1", 1177, 27115), ("srv-2", "MIX Portugal #2", 4976, 27125));
        var siteSnap = new SiteIntegrationsSnapshotDto(
            true,
            new PublicIpSnapshotDto("198.51.100.24", "198.51.100.24", ExternalReachabilityState.Unverified, "Verificado", DateTimeOffset.UtcNow, false),
            180,
            [site]);
        var view = CreateView(panel, siteSnap);
        view.ApplyResponsiveLayout(w, h);
        view.ApplySnapshot(siteSnap);
        view.ApplyRetakeSnapshot(new AutomaticRetakeSnapshotDto(
            true, true, "OK", [],
            [
                BuildRetakeStatus("srv-1", "MIX Portugal #1", 1177, AutomaticRetakeAutomationState.WaitingForCaptains, RetakeRuntimeProfileKind.Retake, false, 741, 10, 1, false, "RESERVADO", RetakeBadgeTone.Yellow, "RETAKE", "Sala #741 · 10/10 jogadores · Aguardando capitães · 1/2"),
                BuildRetakeStatus("srv-2", "MIX Portugal #2", 4976, AutomaticRetakeAutomationState.CasualRunning, RetakeRuntimeProfileKind.CasualMix, true, 742, 10, 2, true, "CASUAL", RetakeBadgeTone.Blue, "CASUAL", "Brics ativo · Escolha das equipas")
            ],
            [], DateTimeOffset.UtcNow));

        view.Measure(new Size(w, h));
        view.Arrange(new Rect(0, 0, w, h));
        view.UpdateLayout();

        Assert.True(view.ActualWidth > 0);
        Assert.True(view.ActualHeight > 0);
    });

    private static T? FindDescendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) return null;
        if (root is T match) return match;
        if (root is ContentControl cc && cc.Content is DependencyObject ccChild)
        {
            var found = FindDescendant<T>(ccChild);
            if (found is not null) return found;
        }
        if (root is Visual || root is System.Windows.Media.Media3D.Visual3D)
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var found = FindDescendant<T>(VisualTreeHelper.GetChild(root, i));
                if (found is not null) return found;
            }
        }
        foreach (var obj in LogicalTreeHelper.GetChildren(root))
        {
            if (obj is DependencyObject child)
            {
                var found = FindDescendant<T>(child);
                if (found is not null) return found;
            }
        }
        return null;
    }
}
