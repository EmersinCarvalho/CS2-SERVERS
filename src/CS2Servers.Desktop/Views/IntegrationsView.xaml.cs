using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CS2Servers.Contracts;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.Services;
using CS2Servers.Desktop.ViewModels;

namespace CS2Servers.Desktop.Views;

public sealed record SiteCardViewModel(
    SiteIntegrationDto Source,
    string Name,
    string ApiHostDisplay,
    string StateLabel,
    Brush StateBadgeFg,
    Brush StateBadgeBg,
    Brush CardBorderBrush,
    string LastSyncText,
    string NextSyncText,
    string SummaryLine,
    string PauseButtonLabel,
    bool HasError,
    string ErrorText);

public sealed record SiteMappingRowViewModel(
    string InstanceTitle,
    string MappingSubtitle,
    string DotrakIdLabel,
    Brush DotrakIdBadgeFg,
    Brush DotrakIdBadgeBg,
    Brush DotrakIdBadgeBorder,
    string Endpoint,
    string StatusLabel,
    Brush StatusFg,
    Brush StatusBg,
    string SignalsText,
    string ErrorText,
    string ConfirmedText);

public sealed record SiteHistoryRowViewModel(
    string Action,
    string Summary,
    string TimestampText,
    Brush BadgeFg,
    Brush BadgeBg);

public partial class IntegrationsView : UserControl, IModuleView
{
    private static readonly SolidColorBrush BrushSuccess = Freeze(0x34, 0xD3, 0x99);
    private static readonly SolidColorBrush BrushSuccessBg = Freeze(0x1F, 0x34, 0xD3, 0x99);
    private static readonly SolidColorBrush BrushWarning = Freeze(0xFB, 0xBF, 0x24);
    private static readonly SolidColorBrush BrushWarningBg = Freeze(0x1F, 0xFB, 0xBF, 0x24);
    private static readonly SolidColorBrush BrushError = Freeze(0xF8, 0x71, 0x71);
    private static readonly SolidColorBrush BrushErrorBg = Freeze(0x1F, 0xF8, 0x71, 0x71);
    private static readonly SolidColorBrush BrushMuted = Freeze(0x94, 0xA3, 0xB8);
    private static readonly SolidColorBrush BrushMutedBg = Freeze(0x1A, 0x94, 0xA3, 0xB8);
    private static readonly SolidColorBrush BrushAccent = Freeze(0x5E, 0xEA, 0xD4);
    private static readonly SolidColorBrush BrushBorder = Freeze(0x26, 0x33, 0x44);

    private static SolidColorBrush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush Freeze(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private readonly PanelViewModel panel;
    private readonly Func<CancellationToken, Task<SiteIntegrationsSnapshotDto>> loadSnapshotAsync;
    private readonly Func<SaveSiteIntegrationRequest, CancellationToken, Task<SiteSyncActionResultDto>> saveSiteAsync;
    private readonly Func<string, CancellationToken, Task<SiteSyncActionResultDto>> deleteSiteAsync;
    private readonly Func<string, bool, CancellationToken, Task<SiteSyncActionResultDto>> setPausedAsync;
    private readonly Func<string, CancellationToken, Task<SiteSyncActionResultDto>> testSiteAsync;
    private readonly Func<string, CancellationToken, Task<SiteSyncActionResultDto>> syncSiteNowAsync;

    private SiteIntegrationsSnapshotDto? currentSnapshot;
    private string? selectedSiteId;
    private bool busy;
    private bool disposed;

    public IntegrationsView(
        PanelViewModel panel,
        Func<CancellationToken, Task<SiteIntegrationsSnapshotDto>> loadSnapshotAsync,
        Func<SaveSiteIntegrationRequest, CancellationToken, Task<SiteSyncActionResultDto>> saveSiteAsync,
        Func<string, CancellationToken, Task<SiteSyncActionResultDto>> deleteSiteAsync,
        Func<string, bool, CancellationToken, Task<SiteSyncActionResultDto>> setPausedAsync,
        Func<string, CancellationToken, Task<SiteSyncActionResultDto>> testSiteAsync,
        Func<string, CancellationToken, Task<SiteSyncActionResultDto>> syncSiteNowAsync)
    {
        InitializeComponent();
        this.panel = panel;
        this.loadSnapshotAsync = loadSnapshotAsync;
        this.saveSiteAsync = saveSiteAsync;
        this.deleteSiteAsync = deleteSiteAsync;
        this.setPausedAsync = setPausedAsync;
        this.testSiteAsync = testSiteAsync;
        this.syncSiteNowAsync = syncSiteNowAsync;
    }

    public bool HasActiveOperation => busy;
    public string ActiveOperationDescription => "Sincronização com site externo";
    public event Action? ActiveOperationCompleted;

    public void TriggerAddSite() => OpenSiteDialog(existing: null, suggestedName: "Dotrak");
    public void CancelActiveOperation() { }
    public void SaveUiState(ModuleUiStateCache cache) { }
    public void RestoreUiState(ModuleUiStateCache cache) { }
    public void ApplyResponsiveLayout(double centralWidth, double centralHeight) { }

    public void OnNavigatedTo()
    {
        if (!disposed)
            _ = RefreshAsync();
    }

    public void OnNavigatedFrom() { }

    public async Task RefreshAsync()
    {
        if (disposed) return;
        try
        {
            var snap = await loadSnapshotAsync(CancellationToken.None);
            if (!disposed)
                ApplySnapshot(snap);
        }
        catch (Exception ex)
        {
            if (!disposed)
                ShowFeedback($"Não foi possível carregar integrações: {ex.Message}", isError: true);
        }
    }

    public void ApplySnapshot(SiteIntegrationsSnapshotDto snapshot)
    {
        currentSnapshot = snapshot;

        WorkerStatusDot.Fill = snapshot.WorkerOnline ? BrushSuccess : BrushWarning;
        WorkerStatusText.Text = snapshot.WorkerOnline
            ? "Worker 24/7: Online (sincroniza mesmo com a janela fechada)"
            : "Worker 24/7: Offline (sincronização automática parada)";

        string ipDisplay = snapshot.PublicIp.CurrentIp ?? snapshot.PublicIp.LastValidIp ?? "Indisponível";
        PublicIpText.Text = ipDisplay;
        PublicIpNoteText.Text = snapshot.PublicIp.StatusSummary;

        if (snapshot.Sites.Count == 0)
        {
            EmptyDotrakCard.Visibility = Visibility.Visible;
            SitesCardsList.ItemsSource = null;
            SelectedSiteDetailPanel.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyDotrakCard.Visibility = Visibility.Collapsed;
        if (string.IsNullOrEmpty(selectedSiteId) || !snapshot.Sites.Any(s => s.Id == selectedSiteId))
            selectedSiteId = snapshot.Sites[0].Id;

        var cards = snapshot.Sites.Select(s =>
        {
            var (fg, bg) = s.ConnectionState switch
            {
                SiteConnectionState.Active => (BrushSuccess, BrushSuccessBg),
                SiteConnectionState.Paused => (BrushMuted, BrushMutedBg),
                SiteConnectionState.Degraded => (BrushWarning, BrushWarningBg),
                SiteConnectionState.AuthError or SiteConnectionState.Offline => (BrushError, BrushErrorBg),
                _ => (BrushMuted, BrushMutedBg)
            };
            string hostDisplay = Uri.TryCreate(s.ApiUrl, UriKind.Absolute, out var uri) ? uri.Host : s.ApiUrl;
            bool isSelected = string.Equals(s.Id, selectedSiteId, StringComparison.OrdinalIgnoreCase);

            return new SiteCardViewModel(
                s,
                s.Name,
                hostDisplay,
                s.ConnectionStatusLabel,
                fg,
                bg,
                isSelected ? BrushAccent : BrushBorder,
                s.LastSyncAtUtc.HasValue ? s.LastSyncAtUtc.Value.LocalDateTime.ToString("dd/MM HH:mm:ss") : "Nunca",
                s.NextSyncAtUtc.HasValue ? s.NextSyncAtUtc.Value.LocalDateTime.ToString("HH:mm:ss") : (s.IsPaused ? "Pausado" : "—"),
                $"{s.PublishedInstancesCount} instância(s) publicada(s) · Heartbeat {s.HeartbeatIntervalSeconds}s · Expiração Dotrak {snapshot.DefaultHeartbeatTimeoutSeconds}s",
                s.IsPaused ? "Retomar" : "Pausar",
                !string.IsNullOrWhiteSpace(s.LastError),
                s.LastError ?? string.Empty);
        }).ToArray();

        SitesCardsList.ItemsSource = cards;

        var selected = snapshot.Sites.FirstOrDefault(s => s.Id == selectedSiteId);
        if (selected is null)
        {
            SelectedSiteDetailPanel.Visibility = Visibility.Collapsed;
            return;
        }

        SelectedSiteDetailPanel.Visibility = Visibility.Visible;
        SelectedSiteHeaderText.Text = $"DETALHES · {selected.Name.ToUpperInvariant()}";

        var publishedRows = selected.Mappings
            .Where(m => m.Enabled && m.SiteServerId > 0)
            .Select(m =>
            {
                bool needsMigration = m.RequiresIdMigration || m.SiteServerId is > 0 and < 1000;
                var (stLabel, stFg, stBg) = needsMigration
                    ? ("Bloqueado (ID legado)", BrushWarning, BrushWarningBg)
                    : m.LastSentStatus switch
                    {
                        SitePublishedInstanceStatus.Online => ("Online", BrushSuccess, BrushSuccessBg),
                        SitePublishedInstanceStatus.Starting => ("A iniciar", BrushWarning, BrushWarningBg),
                        SitePublishedInstanceStatus.Unconfirmed => ("Não confirmado", BrushWarning, BrushWarningBg),
                        _ => ("Offline", BrushError, BrushErrorBg)
                    };
                string portText = m.ManagerInstancePort > 0
                    ? $"Porta {m.ManagerInstancePort}"
                    : (m.LastSentPort > 0 ? $"Porta {m.LastSentPort}" : "Porta —");
                string dotrakIdLabel = needsMigration
                    ? $"ID legado #{m.SiteServerId} — migrar"
                    : $"ID Dotrak: {m.SiteServerId}";
                Brush idFg = needsMigration ? BrushWarning : BrushAccent;
                Brush idBg = needsMigration ? BrushWarningBg : BrushMutedBg;
                Brush idBorder = needsMigration ? BrushWarning : BrushBorder;
                string procTxt = m.LastProcessStarted ? "Processo OK" : "Processo parado";
                string readyTxt = m.LastCs2Ready ? "CS2 pronto" : "CS2 não pronto";
                string extTxt = m.LastExternalReachability switch
                {
                    ExternalReachabilityState.Confirmed => "Externo confirmado",
                    ExternalReachabilityState.CgnatLikely => "CGNAT provável",
                    ExternalReachabilityState.Unverified => "Externo não confirmado",
                    _ => "Externo indisponível"
                };

                return new SiteMappingRowViewModel(
                    m.ManagerInstanceName,
                    $"{m.ManagerInstanceId} · {portText}",
                    dotrakIdLabel,
                    idFg,
                    idBg,
                    idBorder,
                    m.LastSentEndpoint,
                    stLabel,
                    stFg,
                    stBg,
                    $"{procTxt} · {readyTxt} · {extTxt}",
                    m.LastError ?? string.Empty,
                    m.LastConfirmedAtUtc.HasValue ? m.LastConfirmedAtUtc.Value.LocalDateTime.ToString("dd/MM HH:mm:ss") : "—");
            }).ToArray();

        bool hasLegacy = selected.Mappings.Any(m => m.Enabled && (m.RequiresIdMigration || m.SiteServerId is > 0 and < 1000));
        LegacyMigrationWarningBanner.Visibility = hasLegacy ? Visibility.Visible : Visibility.Collapsed;
        MappingsList.ItemsSource = publishedRows;
        NoMappingsText.Visibility = publishedRows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        var historyRows = selected.History
            .Select(h => new SiteHistoryRowViewModel(
                h.Action,
                h.Summary,
                h.TimestampUtc.LocalDateTime.ToString("dd/MM HH:mm:ss"),
                h.Succeeded ? BrushSuccess : BrushError,
                h.Succeeded ? BrushSuccessBg : BrushErrorBg))
            .ToArray();

        SyncHistoryList.ItemsSource = historyRows;
        NoHistoryText.Visibility = historyRows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowFeedback(string message, bool isError)
    {
        FeedbackText.Text = message;
        if (TryFindResource(isError ? "ErrorBannerBorder" : "InfoBannerBorder") is Style st)
            FeedbackBanner.Style = st;
        FeedbackBanner.Visibility = Visibility.Visible;
    }

    private void DismissFeedbackClick(object sender, RoutedEventArgs e) => FeedbackBanner.Visibility = Visibility.Collapsed;

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();
    private void OnConfigureDotrakClick(object sender, RoutedEventArgs e) => OpenSiteDialog(existing: null, suggestedName: "Dotrak");

    private void OnSiteCardClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SiteCardViewModel vm } && currentSnapshot is not null)
        {
            selectedSiteId = vm.Source.Id;
            ApplySnapshot(currentSnapshot);
        }
    }

    private void OpenSiteDialog(SiteIntegrationDto? existing, string? suggestedName = null)
    {
        var options = panel.AllInstances
            .Where(i => i.IsProfileMode)
            .Select(i => new IntegrationInstanceOption(i.Data.Id, i.Data.Name, i.Data.Port))
            .ToArray();

        var dlg = new SiteIntegrationDialog(Window.GetWindow(this), options, existing, suggestedName);
        if (dlg.ShowDialog() != true || dlg.ResultRequest is not { } req)
            return;

        _ = RunActionAsync(() => saveSiteAsync(req, CancellationToken.None));
    }

    private async void OnTestSiteClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SiteCardViewModel vm })
        {
            e.Handled = true;
            selectedSiteId = vm.Source.Id;
            await RunActionAsync(() => testSiteAsync(vm.Source.Id, CancellationToken.None));
        }
    }

    private async void OnSyncSiteClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SiteCardViewModel vm })
        {
            e.Handled = true;
            selectedSiteId = vm.Source.Id;
            await RunActionAsync(() => syncSiteNowAsync(vm.Source.Id, CancellationToken.None));
        }
    }

    private async void OnTogglePauseSiteClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SiteCardViewModel vm })
        {
            e.Handled = true;
            selectedSiteId = vm.Source.Id;
            await RunActionAsync(() => setPausedAsync(vm.Source.Id, !vm.Source.IsPaused, CancellationToken.None));
        }
    }

    private void OnEditSiteClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SiteCardViewModel vm })
        {
            e.Handled = true;
            selectedSiteId = vm.Source.Id;
            OpenSiteDialog(vm.Source);
        }
    }

    private async void OnDeleteSiteClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SiteCardViewModel vm })
        {
            e.Handled = true;
            if (MessageBox.Show(Window.GetWindow(this),
                    $"Remover a integração '{vm.Name}' e a respetiva credencial DPAPI?",
                    "Remover integração",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            await RunActionAsync(() => deleteSiteAsync(vm.Source.Id, CancellationToken.None));
        }
    }

    private async Task RunActionAsync(Func<Task<SiteSyncActionResultDto>> action)
    {
        if (busy) return;
        busy = true;
        RefreshBtn.IsEnabled = false;
        try
        {
            var result = await action();
            if (result.Snapshot is not null)
                ApplySnapshot(result.Snapshot);
            ShowFeedback(result.Message, isError: !result.Succeeded);
        }
        catch (Exception ex)
        {
            ShowFeedback($"Erro na operação de integração: {ex.Message}", isError: true);
        }
        finally
        {
            busy = false;
            RefreshBtn.IsEnabled = true;
            ActiveOperationCompleted?.Invoke();
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        SitesCardsList.ItemsSource = null;
        MappingsList.ItemsSource = null;
        SyncHistoryList.ItemsSource = null;
        ActiveOperationCompleted = null;
    }
}
