using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CS2Servers.Contracts;
using CS2Servers.Core.Integrations;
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
    string ErrorText,
    double CardWidth = 390,
    string LastSentSequenceText = "—",
    string LastAcceptedSequenceText = "—");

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
    string ConfirmedText,
    string ManagerInstanceId = "",
    int DotrakIntegrationId = 0,
    bool ShowRetakeStatus = false,
    string RetakeHeadline = "",
    string RetakeSubline = "",
    string RetakeMetaLine = "",
    Brush? RetakeBadgeFg = null,
    Brush? RetakeBadgeBg = null,
    AutomaticRetakeInstanceStatusDto? RetakeStatus = null);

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
    private static readonly SolidColorBrush BrushInfo = Freeze(0x60, 0xA5, 0xFA);
    private static readonly SolidColorBrush BrushInfoBg = Freeze(0x1F, 0x60, 0xA5, 0xFA);
    private static readonly SolidColorBrush BrushOrange = Freeze(0xFB, 0x92, 0x3C);
    private static readonly SolidColorBrush BrushOrangeBg = Freeze(0x1F, 0xFB, 0x92, 0x3C);
    private static readonly SolidColorBrush BrushPurple = Freeze(0xC0, 0x84, 0xFC);
    private static readonly SolidColorBrush BrushPurpleBg = Freeze(0x1F, 0xC0, 0x84, 0xFC);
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
    private readonly Func<string, CancellationToken, Task<SiteSyncActionResultDto>>? recoverSiteSyncAsync;
    private readonly Func<CancellationToken, Task<AutomaticRetakeSnapshotDto>>? loadRetakeSnapshotAsync;
    private readonly Func<SaveAutomaticRetakeConfigRequest, CancellationToken, Task<AutomaticRetakeActionResultDto>>? saveRetakeConfigAsync;
    private readonly Func<AutomaticRetakeActionRequest, CancellationToken, Task<AutomaticRetakeActionResultDto>>? executeRetakeActionAsync;
    private readonly Func<AutomaticRetakeInstanceConfigDto, int, RetakeValidationResultDto>? validateRetakeConfig;
    private readonly Func<IReadOnlyList<string>>? getAvailableMaps;

    private SiteIntegrationsSnapshotDto? currentSnapshot;
    private AutomaticRetakeSnapshotDto? currentRetakeSnapshot;
    private string? selectedSiteId;
    private string lastRenderedHistoryKey = string.Empty;
    private double currentCardWidth = 390;
    private bool busy;
    private bool disposed;

    public IntegrationsView(
        PanelViewModel panel,
        Func<CancellationToken, Task<SiteIntegrationsSnapshotDto>> loadSnapshotAsync,
        Func<SaveSiteIntegrationRequest, CancellationToken, Task<SiteSyncActionResultDto>> saveSiteAsync,
        Func<string, CancellationToken, Task<SiteSyncActionResultDto>> deleteSiteAsync,
        Func<string, bool, CancellationToken, Task<SiteSyncActionResultDto>> setPausedAsync,
        Func<string, CancellationToken, Task<SiteSyncActionResultDto>> testSiteAsync,
        Func<string, CancellationToken, Task<SiteSyncActionResultDto>> syncSiteNowAsync,
        Func<string, CancellationToken, Task<SiteSyncActionResultDto>>? recoverSiteSyncAsync = null,
        Func<CancellationToken, Task<AutomaticRetakeSnapshotDto>>? loadRetakeSnapshotAsync = null,
        Func<SaveAutomaticRetakeConfigRequest, CancellationToken, Task<AutomaticRetakeActionResultDto>>? saveRetakeConfigAsync = null,
        Func<AutomaticRetakeActionRequest, CancellationToken, Task<AutomaticRetakeActionResultDto>>? executeRetakeActionAsync = null,
        Func<AutomaticRetakeInstanceConfigDto, int, RetakeValidationResultDto>? validateRetakeConfig = null,
        Func<IReadOnlyList<string>>? getAvailableMaps = null)
    {
        InitializeComponent();
        this.panel = panel;
        this.loadSnapshotAsync = loadSnapshotAsync;
        this.saveSiteAsync = saveSiteAsync;
        this.deleteSiteAsync = deleteSiteAsync;
        this.setPausedAsync = setPausedAsync;
        this.testSiteAsync = testSiteAsync;
        this.syncSiteNowAsync = syncSiteNowAsync;
        this.recoverSiteSyncAsync = recoverSiteSyncAsync;
        this.loadRetakeSnapshotAsync = loadRetakeSnapshotAsync;
        this.saveRetakeConfigAsync = saveRetakeConfigAsync;
        this.executeRetakeActionAsync = executeRetakeActionAsync;
        this.validateRetakeConfig = validateRetakeConfig;
        this.getAvailableMaps = getAvailableMaps;
    }

    public bool HasActiveOperation => busy;
    public string ActiveOperationDescription => "Sincronização com site externo";
    public event Action? ActiveOperationCompleted;

    public void TriggerAddSite() => OpenSiteDialog(existing: null, suggestedName: "Dotrak");
    public void CancelActiveOperation() { }
    public void SaveUiState(ModuleUiStateCache cache) { }
    public void RestoreUiState(ModuleUiStateCache cache) { }
    public void ApplyResponsiveLayout(double centralWidth, double centralHeight)
    {
        double target = centralWidth <= 0 ? 390 : Math.Clamp(centralWidth - 40, 290, 390);
        if (Math.Abs(target - currentCardWidth) < 1)
            return;

        currentCardWidth = target;
        if (currentSnapshot is not null && !disposed)
            ApplySnapshot(currentSnapshot);
    }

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
            if (loadRetakeSnapshotAsync is not null)
            {
                try { currentRetakeSnapshot = await loadRetakeSnapshotAsync(CancellationToken.None); }
                catch { }
            }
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

    public void ApplyRetakeSnapshot(AutomaticRetakeSnapshotDto retakeSnapshot)
    {
        currentRetakeSnapshot = retakeSnapshot;
        if (currentSnapshot is not null && !disposed)
            ApplySnapshot(currentSnapshot);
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

            DateTimeOffset? confirmedAt = s.LastConfirmedAtUtc ?? s.LastSyncAtUtc;
            string detailError = !string.IsNullOrWhiteSpace(s.LastFailureDetail)
                ? s.LastFailureDetail!
                : (s.LastError ?? string.Empty);
            string sentSeqText = s.LastSentSequence > 0
                ? $"#{s.LastSentSequence}"
                : (s.LastSequence > 0 ? $"#{s.LastSequence}" : "—");
            string acceptedSeqText = s.LastAcceptedSequence.HasValue && s.LastAcceptedSequence.Value > 0
                ? $"#{s.LastAcceptedSequence.Value}"
                : "—";

            return new SiteCardViewModel(
                s,
                s.Name,
                hostDisplay,
                s.ConnectionStatusLabel,
                fg,
                bg,
                isSelected ? BrushAccent : BrushBorder,
                confirmedAt.HasValue ? confirmedAt.Value.LocalDateTime.ToString("dd/MM HH:mm:ss") : "Nunca",
                s.NextSyncAtUtc.HasValue ? s.NextSyncAtUtc.Value.LocalDateTime.ToString("HH:mm:ss") : (s.IsPaused ? "Pausado" : "—"),
                $"{s.PublishedInstancesCount} instância(s) publicada(s) · Heartbeat {s.HeartbeatIntervalSeconds}s · Expiração Dotrak {snapshot.DefaultHeartbeatTimeoutSeconds}s",
                s.IsPaused ? "Retomar" : "Pausar",
                !string.IsNullOrWhiteSpace(detailError),
                detailError,
                currentCardWidth,
                sentSeqText,
                acceptedSeqText);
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

                var retakeStatus = currentRetakeSnapshot?.Instances.FirstOrDefault(r =>
                    string.Equals(r.InstanceId, m.ManagerInstanceId, StringComparison.OrdinalIgnoreCase));
                bool showRetake = retakeStatus is not null && (retakeStatus.Enabled || retakeStatus.State != AutomaticRetakeAutomationState.Disabled);
                var (rtFg, rtBg) = (retakeStatus?.BadgeTone ?? RetakeBadgeTone.Gray) switch
                {
                    RetakeBadgeTone.Green => (BrushSuccess, BrushSuccessBg),
                    RetakeBadgeTone.Blue => (BrushInfo, BrushInfoBg),
                    RetakeBadgeTone.Yellow => (BrushWarning, BrushWarningBg),
                    RetakeBadgeTone.Orange => (BrushOrange, BrushOrangeBg),
                    RetakeBadgeTone.Purple => (BrushPurple, BrushPurpleBg),
                    RetakeBadgeTone.Red => (BrushError, BrushErrorBg),
                    _ => (BrushMuted, BrushMutedBg)
                };
                string retakeHeadline = retakeStatus is null ? "" : $"{retakeStatus.HeadlineText}";
                string retakeSubline = retakeStatus?.SublineText ?? "";
                string retakeMeta = retakeStatus is null
                    ? ""
                    : string.Join(" · ", new[]
                    {
                        retakeStatus.BricsConfirmedLoaded.HasValue
                            ? (retakeStatus.BricsConfirmedLoaded.Value ? "Brics OK" : "Brics off")
                            : null,
                        retakeStatus.LastCheckedAtUtc.HasValue
                            ? $"Verif. {retakeStatus.LastCheckedAtUtc.Value.LocalDateTime:HH:mm:ss}"
                            : null,
                        retakeStatus.NextCheckAtUtc.HasValue
                            ? $"Próx. {retakeStatus.NextCheckAtUtc.Value.LocalDateTime:HH:mm:ss}"
                            : null,
                        retakeStatus.LastRestartDurationSeconds.HasValue
                            ? $"Últ. reinício {retakeStatus.LastRestartDurationSeconds.Value:0.0}s"
                            : null
                    }.Where(x => !string.IsNullOrEmpty(x)));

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
                    m.LastConfirmedAtUtc.HasValue ? m.LastConfirmedAtUtc.Value.LocalDateTime.ToString("dd/MM HH:mm:ss") : "—",
                    m.ManagerInstanceId,
                    m.SiteServerId,
                    showRetake,
                    retakeHeadline,
                    retakeSubline,
                    retakeMeta,
                    rtFg,
                    rtBg,
                    retakeStatus);
            }).ToArray();

        bool hasLegacy = selected.Mappings.Any(m => m.Enabled && (m.RequiresIdMigration || m.SiteServerId is > 0 and < 1000));
        LegacyMigrationWarningBanner.Visibility = hasLegacy ? Visibility.Visible : Visibility.Collapsed;
        MappingsList.ItemsSource = publishedRows;
        NoMappingsText.Visibility = publishedRows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        var compactItems = SiteSyncHistorySummarizer.Summarize(
            selected.History,
            maxItems: SiteSyncHistorySummarizer.DefaultCompactMaxItems);
        string historyKey = SiteSyncHistorySummarizer.ComputeDisplayFingerprint(
            selected.Id,
            selected.History.Count,
            compactItems);

        if (!string.Equals(historyKey, lastRenderedHistoryKey, StringComparison.Ordinal))
        {
            lastRenderedHistoryKey = historyKey;
            var historyRows = compactItems
                .Select(h =>
                {
                    var (fg, bg) = !h.Succeeded
                        ? (BrushError, BrushErrorBg)
                        : (h.IsWarning ? (BrushWarning, BrushWarningBg) : (BrushSuccess, BrushSuccessBg));

                    string ts = h.GroupedCount > 1
                        ? h.LatestTimestampUtc.LocalDateTime.ToString("dd/MM HH:mm")
                        : h.LatestTimestampUtc.LocalDateTime.ToString("dd/MM HH:mm:ss");

                    return new SiteHistoryRowViewModel(h.Action, h.Summary, ts, fg, bg);
                })
                .ToArray();

            SyncHistoryList.ItemsSource = historyRows;
            NoHistoryText.Visibility = historyRows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            OpenFullHistoryBtn.IsEnabled = selected.History.Count > 0;
            HistorySummaryCountText.Text = selected.History.Count == 0
                ? "Sem registos ainda"
                : $"A mostrar {historyRows.Length} evento(s) recente(s) · {selected.History.Count} registo(s) no total";
        }
    }

    private void OnOpenFullHistoryClick(object sender, RoutedEventArgs e)
    {
        if (currentSnapshot is null || string.IsNullOrEmpty(selectedSiteId))
            return;

        var selected = currentSnapshot.Sites.FirstOrDefault(s => string.Equals(s.Id, selectedSiteId, StringComparison.OrdinalIgnoreCase));
        if (selected is null)
            return;

        var dlg = new SiteSyncHistoryDialog(Window.GetWindow(this), selected.Name, selected.History);
        dlg.ShowDialog();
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

        var maps = getAvailableMaps?.Invoke();
        var dlg = new SiteIntegrationDialog(
            Window.GetWindow(this),
            options,
            existing,
            suggestedName,
            suggestedUrl: null,
            existingRetakeConfigs: currentRetakeSnapshot?.Configs,
            availableMaps: maps,
            validateRetakeCallback: validateRetakeConfig);
        if (dlg.ShowDialog() != true || dlg.ResultRequest is not { } req)
            return;

        var retakeConfigs = dlg.ResultRetakeConfigs;
        _ = RunActionAsync(async () =>
        {
            var res = await saveSiteAsync(req, CancellationToken.None);
            if (res.Succeeded && saveRetakeConfigAsync is not null && retakeConfigs.Count > 0)
            {
                var failedRetakeMsgs = new List<string>();
                foreach (var rc in retakeConfigs)
                {
                    var rtRes = await saveRetakeConfigAsync(new SaveAutomaticRetakeConfigRequest(rc), CancellationToken.None);
                    if (rtRes.Snapshot is not null)
                        currentRetakeSnapshot = rtRes.Snapshot;
                    if (!rtRes.Succeeded)
                        failedRetakeMsgs.Add($"{rc.InstanceId}: {rtRes.Message}");
                }
                if (failedRetakeMsgs.Count > 0)
                    ShowFeedback($"Integração guardada, mas Retake automático tem avisos: {string.Join(" | ", failedRetakeMsgs)}", isError: true);
            }
            return res;
        });
    }

    private void OnMappingActionsMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SiteMappingRowViewModel row } btn)
            return;

        e.Handled = true;
        var menu = new ContextMenu { PlacementTarget = btn };
        var status = row.RetakeStatus;
        bool isPaused = status?.IsPaused == true;
        bool isMatchActive = status?.MatchActive == true;

        void AddItem(string header, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        AddItem("Verificar reserva agora", () => _ = RunRetakeActionAsync(row, RetakeManualActionKind.CheckNow, confirmRestart: false));
        AddItem(isPaused ? "Retomar automação" : "Pausar automação",
            () => _ = RunRetakeActionAsync(row, isPaused ? RetakeManualActionKind.Resume : RetakeManualActionKind.Pause, confirmRestart: false));
        menu.Items.Add(new Separator());
        AddItem("Iniciar Retake", () => _ = RunRetakeActionAsync(row, RetakeManualActionKind.StartRetake, confirmRestart: true, warnActiveMatch: isMatchActive));
        AddItem("Restaurar modo Casual", () => _ = RunRetakeActionAsync(row, RetakeManualActionKind.RestoreCasual, confirmRestart: true));
        AddItem("Restaurar configuração original", () => _ = RunRetakeActionAsync(row, RetakeManualActionKind.RestoreOriginal, confirmRestart: true, warnActiveMatch: isMatchActive));
        menu.Items.Add(new Separator());
        AddItem("Ver histórico", () => OpenRetakeHistoryFor(row));
        AddItem("Abrir configurações", () => OpenRetakeConfigFor(row));

        btn.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private async Task RunRetakeActionAsync(SiteMappingRowViewModel row, RetakeManualActionKind action, bool confirmRestart, bool warnActiveMatch = false)
    {
        if (executeRetakeActionAsync is null)
        {
            ShowFeedback("Serviço de Retake automático indisponível.", isError: true);
            return;
        }

        if (warnActiveMatch)
        {
            MessageBox.Show(Window.GetWindow(this),
                $"A instância '{row.InstanceTitle}' tem uma partida ativa ou em recuperação.\nPor segurança, não é permitido interrompê-la por esta ação.",
                "Partida ativa protegida",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (confirmRestart)
        {
            string currentState = row.RetakeStatus is null ? "Desconhecido" : $"{row.RetakeStatus.HeadlineText} ({row.RetakeStatus.ActiveProfileSummary})";
            if (MessageBox.Show(Window.GetWindow(this),
                    $"Confirmar ação '{action}' em '{row.InstanceTitle}'?\nEstado atual: {currentState}\n\nO servidor CS2 desta instância será reiniciado de forma controlada.",
                    "Confirmar reinício controlado",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
        }

        try
        {
            var result = await executeRetakeActionAsync(new AutomaticRetakeActionRequest(row.ManagerInstanceId, action), CancellationToken.None);
            if (result.Snapshot is not null)
                ApplyRetakeSnapshot(result.Snapshot);
            ShowFeedback(result.Message, isError: !result.Succeeded);
        }
        catch (Exception ex)
        {
            ShowFeedback($"Falha ao executar ação de Retake automático: {ex.Message}", isError: true);
        }
    }

    private void OpenRetakeHistoryFor(SiteMappingRowViewModel row)
    {
        var entries = (currentRetakeSnapshot?.History ?? [])
            .Where(h => string.Equals(h.InstanceId, row.ManagerInstanceId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        new RetakeHistoryDialog(Window.GetWindow(this), row.InstanceTitle, entries).ShowDialog();
    }

    private void OpenRetakeConfigFor(SiteMappingRowViewModel row)
    {
        var curCfg = currentRetakeSnapshot?.Configs.FirstOrDefault(c =>
                string.Equals(c.InstanceId, row.ManagerInstanceId, StringComparison.OrdinalIgnoreCase))
            ?? AutomaticRetakeInstanceConfigDto.DefaultFor(row.ManagerInstanceId);

        var dlg = new RetakeInstanceConfigDialog(
            Window.GetWindow(this),
            row.ManagerInstanceId,
            row.InstanceTitle,
            row.DotrakIntegrationId,
            curCfg,
            getAvailableMaps?.Invoke(),
            validateRetakeConfig is null ? null : c => validateRetakeConfig(c, row.DotrakIntegrationId));

        if (dlg.ShowDialog() != true || dlg.ResultConfig is not { } updated || saveRetakeConfigAsync is null)
            return;

        _ = Task.Run(async () =>
        {
            var res = await saveRetakeConfigAsync(new SaveAutomaticRetakeConfigRequest(updated), CancellationToken.None);
            await Dispatcher.InvokeAsync(() =>
            {
                if (res.Snapshot is not null)
                    ApplyRetakeSnapshot(res.Snapshot);
                ShowFeedback(res.Message, isError: !res.Succeeded);
            });
        });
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

    private async void OnRecoverSiteSyncClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SiteCardViewModel vm })
        {
            e.Handled = true;
            selectedSiteId = vm.Source.Id;
            var action = recoverSiteSyncAsync ?? syncSiteNowAsync;
            await RunActionAsync(() => action(vm.Source.Id, CancellationToken.None));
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
        lastRenderedHistoryKey = string.Empty;
        ActiveOperationCompleted = null;
    }
}
