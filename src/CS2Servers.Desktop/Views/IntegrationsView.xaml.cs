using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Contracts;
using CS2Servers.Core.Integrations;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.Services;
using CS2Servers.Desktop.ViewModels;

namespace CS2Servers.Desktop.Views;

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
    private readonly Func<string, CancellationToken, Task<SiteSyncActionResultDto>>? recoverSiteSyncAsync;
    private readonly Func<string, string, CancellationToken, Task<SiteSyncActionResultDto>>? syncInstanceNowAsync;
    private readonly Func<string, string, CancellationToken, Task<SiteSyncActionResultDto>>? testInstanceAsync;
    private readonly Func<ValidateAndUpdateCredentialRequest, CancellationToken, Task<SiteSyncActionResultDto>>? validateAndUpdateCredentialAsync;

    private SiteIntegrationsSnapshotDto? currentSnapshot;
    private readonly List<EditableRow> editableRows = [];
    private string lastRenderedHistoryKey = string.Empty;
    private bool suppressDirtyTracking;
    private bool isDirty;
    private bool busy;
    private bool disposed;

    private sealed class EditableRow
    {
        public required string InstanceId { get; init; }
        public required string InstanceName { get; init; }
        public required int Port { get; init; }
        public required int OriginalSiteId { get; set; }
        public required bool OriginalEnabled { get; set; }
        public required TextBox IdBox { get; init; }
        public required CheckBox SyncSwitch { get; init; }
        public required TextBlock RowErrorText { get; init; }
    }

    public IntegrationsView(
        PanelViewModel panel,
        Func<CancellationToken, Task<SiteIntegrationsSnapshotDto>> loadSnapshotAsync,
        Func<SaveSiteIntegrationRequest, CancellationToken, Task<SiteSyncActionResultDto>> saveSiteAsync,
        Func<string, CancellationToken, Task<SiteSyncActionResultDto>> deleteSiteAsync,
        Func<string, bool, CancellationToken, Task<SiteSyncActionResultDto>> setPausedAsync,
        Func<string, CancellationToken, Task<SiteSyncActionResultDto>> testSiteAsync,
        Func<string, CancellationToken, Task<SiteSyncActionResultDto>> syncSiteNowAsync,
        Func<string, CancellationToken, Task<SiteSyncActionResultDto>>? recoverSiteSyncAsync = null,
        Func<string, string, CancellationToken, Task<SiteSyncActionResultDto>>? syncInstanceNowAsync = null,
        Func<string, string, CancellationToken, Task<SiteSyncActionResultDto>>? testInstanceAsync = null,
        Func<ValidateAndUpdateCredentialRequest, CancellationToken, Task<SiteSyncActionResultDto>>? validateAndUpdateCredentialAsync = null)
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
        this.syncInstanceNowAsync = syncInstanceNowAsync;
        this.testInstanceAsync = testInstanceAsync;
        this.validateAndUpdateCredentialAsync = validateAndUpdateCredentialAsync;
    }

    public bool HasActiveOperation => busy;
    public string ActiveOperationDescription => "Sincronização com MixCS2.pt";
    public event Action? ActiveOperationCompleted;

    public void TriggerAddSite() => OpenCustomSiteDialog(existing: null);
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
        if (disposed || busy) return;
        try
        {
            var snap = await loadSnapshotAsync(CancellationToken.None);
            if (!disposed)
                ApplySnapshot(snap);
        }
        catch (Exception ex)
        {
            if (!disposed)
                ShowFeedback($"Não foi possível carregar as integrações: {ex.Message}", isError: true);
        }
    }

    private SiteIntegrationDto? GetMixCs2Site() =>
        currentSnapshot?.Sites.FirstOrDefault(s =>
            s.IsBuiltInMixCs2
            || string.Equals(s.Id, MixCs2Defaults.SiteId, StringComparison.OrdinalIgnoreCase)
            || MixCs2Defaults.IsMixCs2Record(s.Name, s.ApiUrl))
        ?? currentSnapshot?.Sites.FirstOrDefault();

    public void ApplySnapshot(SiteIntegrationsSnapshotDto snapshot)
    {
        currentSnapshot = snapshot;

        // 1. Worker indicator
        WorkerStatusDot.Fill = snapshot.WorkerOnline ? BrushSuccess : BrushWarning;
        WorkerStatusText.Text = snapshot.WorkerOnline ? "Worker online" : "Worker offline";

        var mix = GetMixCs2Site();
        if (mix is null)
        {
            MixSiteNameText.Text = MixCs2Defaults.Name;
            SetMixBadge("Desativado", BrushMuted, BrushMutedBg, BrushBorder);
            MixEnableSwitch.IsChecked = false;
            MixLastSyncText.Text = "—";
            MixNextSyncText.Text = "—";
            MixAssociatedCountText.Text = "0";
            MixOnlineCountText.Text = "0";
            RenderServerRows(null);
            RenderHistory(null);
            RenderCustomSites([]);
            return;
        }

        // Area 1 — MixCS2.pt card
        MixSiteNameText.Text = string.IsNullOrWhiteSpace(mix.Name) ? MixCs2Defaults.Name : mix.Name;
        bool isActiveSetting = mix.Enabled && !mix.IsPaused;
        MixEnableSwitch.IsChecked = isActiveSetting;

        var (badgeText, badgeFg, badgeBg, borderBrush) = !isActiveSetting
            ? ("Desativado", BrushMuted, BrushMutedBg, BrushBorder)
            : mix.ConnectionState switch
            {
                SiteConnectionState.Active => ("Conectado", BrushSuccess, BrushSuccessBg, BrushSuccess),
                SiteConnectionState.Degraded => ("Ligação degradada", BrushWarning, BrushWarningBg, BrushWarning),
                SiteConnectionState.AuthError or SiteConnectionState.Offline => ("Erro de ligação", BrushError, BrushErrorBg, BrushError),
                _ => ("Desativado", BrushMuted, BrushMutedBg, BrushBorder)
            };
        SetMixBadge(badgeText, badgeFg, badgeBg, borderBrush);

        MixLastSyncText.Text = FormatRelativeTime(mix.LastConfirmedAtUtc ?? mix.LastSyncAtUtc);
        MixNextSyncText.Text = mix.NextSyncAtUtc.HasValue && isActiveSetting
            ? FormatRelativeCountdown(mix.NextSyncAtUtc.Value)
            : "—";

        int assocCount = mix.Mappings.Count(m => m.Enabled && SiteIntegrationIdValidator.IsValid(m.SiteServerId));
        int onlineCount = mix.Mappings.Count(m => m.Enabled && SiteIntegrationIdValidator.IsValid(m.SiteServerId) && m.LastSentStatus == SitePublishedInstanceStatus.Online);
        MixAssociatedCountText.Text = assocCount.ToString();
        MixOnlineCountText.Text = onlineCount.ToString();

        if (!mix.HasCredential)
        {
            MixAlertBanner.Visibility = Visibility.Visible;
            MixAlertBanner.Background = (Brush)TryFindResource("StatusWarningSubtle") ?? BrushWarningBg;
            MixAlertBanner.BorderBrush = BrushWarning;
            MixAlertText.Foreground = BrushWarning;
            MixAlertText.Text = "Credencial não configurada. Abre as configurações avançadas (⚙) para configurar o token desta instalação.";
            MixAlertActionBtn.Visibility = Visibility.Visible;
        }
        else if (!string.IsNullOrWhiteSpace(mix.LastError) && isActiveSetting && mix.ConnectionState is SiteConnectionState.AuthError or SiteConnectionState.Offline)
        {
            MixAlertBanner.Visibility = Visibility.Visible;
            MixAlertBanner.Background = (Brush)TryFindResource("StatusErrorSubtle") ?? BrushErrorBg;
            MixAlertBanner.BorderBrush = BrushError;
            MixAlertText.Foreground = BrushError;
            MixAlertText.Text = mix.LastError;
            MixAlertActionBtn.Visibility = Visibility.Visible;
        }
        else
        {
            MixAlertBanner.Visibility = Visibility.Collapsed;
        }

        // Preserve unsaved inline edits when background refresh ticks arrive.
        if (!isDirty)
            RenderServerRows(mix);

        RenderHistory(mix);

        var customSites = snapshot.Sites.Where(s => s.Id != mix.Id).ToArray();
        RenderCustomSites(customSites);
    }

    private void SetMixBadge(string label, Brush fg, Brush bg, Brush border)
    {
        MixStateBadgeText.Text = label;
        MixStateBadgeText.Foreground = fg;
        MixStateBadge.Background = bg;
        MixCs2Card.BorderBrush = border;
    }

    private void RenderServerRows(SiteIntegrationDto? mix)
    {
        suppressDirtyTracking = true;
        try
        {
            ServerRowsPanel.Children.Clear();
            editableRows.Clear();
            isDirty = false;
            SaveChangesBtn.Visibility = Visibility.Collapsed;
            PendingValidationText.Visibility = Visibility.Collapsed;

            // Combine all local instances + any persisted mappings not currently in panel.AllInstances.
            var byId = new Dictionary<string, (string Id, string Name, int Port)>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in panel.AllInstances.Where(x => x.IsProfileMode))
                byId[v.Data.Id] = (v.Data.Id, v.Data.Name, v.Data.Port);

            if (mix is not null)
            {
                foreach (var m in mix.Mappings)
                {
                    if (!byId.ContainsKey(m.ManagerInstanceId))
                        byId[m.ManagerInstanceId] = (m.ManagerInstanceId, m.ManagerInstanceName, m.ManagerInstancePort > 0 ? m.ManagerInstancePort : m.LastSentPort);
                }
            }

            if (byId.Count == 0)
            {
                NoInstancesPanel.Visibility = Visibility.Visible;
                return;
            }
            NoInstancesPanel.Visibility = Visibility.Collapsed;

            var mapByInst = mix?.Mappings.ToDictionary(m => m.ManagerInstanceId, StringComparer.OrdinalIgnoreCase)
                ?? new Dictionary<string, SiteInstanceMappingDto>(StringComparer.OrdinalIgnoreCase);

            foreach (var inst in byId.Values.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
            {
                mapByInst.TryGetValue(inst.Id, out var mapping);
                int curSiteId = mapping?.SiteServerId ?? 0;
                bool curEnabled = mapping?.Enabled == true && SiteIntegrationIdValidator.IsValid(curSiteId);

                var rowGrid = new Grid();
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.45, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.65, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.95, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.85, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.5, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.95, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                // Col 0: Servidor
                var serverStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
                serverStack.Children.Add(new TextBlock
                {
                    Text = inst.Name,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Res("TextPrimary", Brushes.White),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                serverStack.Children.Add(new TextBlock
                {
                    Text = inst.Id,
                    FontSize = 10.5,
                    FontFamily = new FontFamily("Consolas"),
                    Foreground = Res("TextTertiary", BrushMuted),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                Grid.SetColumn(serverStack, 0);
                rowGrid.Children.Add(serverStack);

                // Col 1: Porta
                var portText = new TextBlock
                {
                    Text = inst.Port > 0 ? inst.Port.ToString() : "—",
                    FontSize = 12,
                    FontFamily = new FontFamily("Consolas"),
                    Foreground = Res("TextSecondary", BrushMuted),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0)
                };
                Grid.SetColumn(portText, 1);
                rowGrid.Children.Add(portText);

                // Col 2: ID Dotrak inline
                var idBox = new TextBox
                {
                    Text = curSiteId > 0 ? curSiteId.ToString() : string.Empty,
                    Width = 86,
                    Padding = new Thickness(8, 4, 8, 4),
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = "ID numérico de 4 dígitos (1000–9999)"
                };
                AutomationProperties.SetAutomationId(idBox, $"IntRowIdBox_{inst.Id}");
                Grid.SetColumn(idBox, 2);
                rowGrid.Children.Add(idBox);

                // Col 3: Sincronização (Switch)
                var syncSwitch = new CheckBox
                {
                    IsChecked = curEnabled,
                    Content = curEnabled ? "Ativada" : "Desativada",
                    FontSize = 11.5,
                    Foreground = Res("TextSecondary", BrushMuted),
                    VerticalAlignment = VerticalAlignment.Center
                };
                if (TryFindResource("ToggleSwitchStyle") is Style swStyle)
                    syncSwitch.Style = swStyle;
                AutomationProperties.SetAutomationId(syncSwitch, $"IntRowSwitch_{inst.Id}");
                Grid.SetColumn(syncSwitch, 3);
                rowGrid.Children.Add(syncSwitch);

                // Col 4: Estado + mensagem amigável + botão Abrir Painel DEV (se SERVER_ARCHIVED)
                var statusStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 8, 0) };
                bool hasErr = !string.IsNullOrWhiteSpace(mapping?.LastError);
                bool isArchived = SiteIntegrationErrorCatalog.IsArchivedError(mapping?.LastErrorCode, mapping?.LastError);

                var (stLabel, stFg, stBg) = mapping is null || !mapping.Enabled
                    ? ("Não associado", BrushMuted, BrushMutedBg)
                    : hasErr
                        ? (isArchived ? "Arquivado" : "Erro", BrushError, BrushErrorBg)
                        : mapping.LastSentStatus switch
                        {
                            SitePublishedInstanceStatus.Online => ("Online", BrushSuccess, BrushSuccessBg),
                            SitePublishedInstanceStatus.Starting => ("A iniciar", BrushWarning, BrushWarningBg),
                            SitePublishedInstanceStatus.Unconfirmed => ("Por confirmar", BrushWarning, BrushWarningBg),
                            _ => ("Offline", BrushMuted, BrushMutedBg)
                        };

                statusStack.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(7, 2, 7, 2),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Background = stBg,
                    Child = new TextBlock { Text = stLabel, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = stFg }
                });

                if (hasErr && mapping is not null)
                {
                    var friendly = SiteIntegrationErrorCatalog.Resolve(mapping.LastErrorCode, fallbackMessage: mapping.LastError);
                    statusStack.Children.Add(new TextBlock
                    {
                        Text = friendly.UserMessage,
                        FontSize = 10.5,
                        Foreground = BrushError,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 3, 0, 0)
                    });
                    if (friendly.ShowDevPanelAction)
                    {
                        var devBtn = new Button
                        {
                            Content = "Abrir Painel DEV",
                            Padding = new Thickness(8, 2, 8, 2),
                            FontSize = 10.5,
                            HorizontalAlignment = HorizontalAlignment.Left,
                            Margin = new Thickness(0, 4, 0, 0)
                        };
                        AutomationProperties.SetAutomationId(devBtn, $"OpenDevPanelBtn_{inst.Id}");
                        devBtn.Click += (_, _) => OpenUrlSafely(MixCs2Defaults.DevPanelUrl);
                        statusStack.Children.Add(devBtn);
                    }
                }
                Grid.SetColumn(statusStack, 4);
                rowGrid.Children.Add(statusStack);

                // Col 5: Última confirmação
                var confText = new TextBlock
                {
                    Text = FormatRelativeTime(mapping?.LastConfirmedAtUtc),
                    FontSize = 11.5,
                    Foreground = Res("TextSecondary", BrushMuted),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0)
                };
                Grid.SetColumn(confText, 5);
                rowGrid.Children.Add(confText);

                // Col 6: Ações (menu ⋮ compacto)
                var menuBtn = new Button
                {
                    Content = "⋮",
                    Width = 30,
                    Height = 28,
                    Padding = new Thickness(0),
                    FontSize = 15,
                    FontWeight = FontWeights.Bold,
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = "Ações deste servidor"
                };
                if (TryFindResource("GhostButton") is Style gb)
                    menuBtn.Style = gb;
                menuBtn.Click += (_, _) => OpenRowContextMenu(menuBtn, mix, inst.Id, inst.Name, mapping);
                Grid.SetColumn(menuBtn, 6);
                rowGrid.Children.Add(menuBtn);

                var rowErr = new TextBlock
                {
                    FontSize = 11,
                    Foreground = BrushError,
                    Margin = new Thickness(0, 4, 0, 0),
                    TextWrapping = TextWrapping.Wrap,
                    Visibility = Visibility.Collapsed
                };

                var outerStack = new StackPanel();
                outerStack.Children.Add(rowGrid);
                outerStack.Children.Add(rowErr);

                var rowBorder = new Border
                {
                    Background = Res("BgInput", BrushMutedBg),
                    BorderBrush = hasErr ? BrushError : Res("BorderSubtle", BrushBorder),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(12, 9, 12, 9),
                    Margin = new Thickness(0, 0, 0, 6),
                    Child = outerStack
                };

                var entry = new EditableRow
                {
                    InstanceId = inst.Id,
                    InstanceName = inst.Name,
                    Port = inst.Port,
                    OriginalSiteId = curSiteId,
                    OriginalEnabled = curEnabled,
                    IdBox = idBox,
                    SyncSwitch = syncSwitch,
                    RowErrorText = rowErr
                };
                editableRows.Add(entry);

                idBox.TextChanged += (_, _) => OnRowFieldEdited(entry);
                syncSwitch.Checked += (_, _) =>
                {
                    syncSwitch.Content = "Ativada";
                    OnRowFieldEdited(entry);
                };
                syncSwitch.Unchecked += (_, _) =>
                {
                    syncSwitch.Content = "Desativada";
                    OnRowFieldEdited(entry);
                };

                ServerRowsPanel.Children.Add(rowBorder);
            }
        }
        finally
        {
            suppressDirtyTracking = false;
        }
    }

    private void OnRowFieldEdited(EditableRow _)
    {
        if (suppressDirtyTracking) return;
        bool dirty = false;
        foreach (var r in editableRows)
        {
            int.TryParse(r.IdBox.Text.Trim(), out int parsed);
            bool swOn = r.SyncSwitch.IsChecked == true;
            if (parsed != r.OriginalSiteId || swOn != r.OriginalEnabled)
            {
                dirty = true;
                break;
            }
        }

        isDirty = dirty;
        SaveChangesBtn.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
        ValidateRowsInline(showErrors: false);
    }

    private bool ValidateRowsInline(bool showErrors)
    {
        var seenIds = new Dictionary<int, string>();
        bool allValid = true;
        string? firstErr = null;

        foreach (var r in editableRows)
        {
            r.RowErrorText.Visibility = Visibility.Collapsed;
            r.RowErrorText.Text = string.Empty;

            bool enabled = r.SyncSwitch.IsChecked == true;
            string raw = r.IdBox.Text.Trim();
            if (string.IsNullOrEmpty(raw))
            {
                if (enabled)
                {
                    allValid = false;
                    string msg = SiteIntegrationErrorCatalog.Resolve(SiteIntegrationErrorCatalog.InvalidServerId).UserMessage;
                    if (showErrors) { r.RowErrorText.Text = msg; r.RowErrorText.Visibility = Visibility.Visible; }
                    firstErr ??= $"{r.InstanceName}: {msg}";
                }
                continue;
            }

            if (!int.TryParse(raw, out int parsed) || !SiteIntegrationIdValidator.IsValid(parsed))
            {
                allValid = false;
                string msg = SiteIntegrationErrorCatalog.Resolve(SiteIntegrationErrorCatalog.InvalidServerId).UserMessage;
                if (showErrors) { r.RowErrorText.Text = msg; r.RowErrorText.Visibility = Visibility.Visible; }
                firstErr ??= $"{r.InstanceName}: {msg}";
                continue;
            }

            if (enabled)
            {
                if (seenIds.TryGetValue(parsed, out string? other))
                {
                    allValid = false;
                    string msg = $"ID {parsed} duplicado (já usado por '{other}').";
                    if (showErrors) { r.RowErrorText.Text = msg; r.RowErrorText.Visibility = Visibility.Visible; }
                    firstErr ??= msg;
                }
                else
                {
                    seenIds[parsed] = r.InstanceName;
                }
            }
        }

        if (showErrors && firstErr is not null)
        {
            PendingValidationText.Text = firstErr;
            PendingValidationText.Visibility = Visibility.Visible;
        }
        else if (allValid)
        {
            PendingValidationText.Visibility = Visibility.Collapsed;
        }

        return allValid;
    }

    private void OpenRowContextMenu(Button anchor, SiteIntegrationDto? mix, string instanceId, string instanceName, SiteInstanceMappingDto? mapping)
    {
        var menu = new ContextMenu();
        if (TryFindResource(typeof(ContextMenu)) is Style cmStyle) menu.Style = cmStyle;

        void AddItem(string header, bool enabled, Action onClick)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            if (TryFindResource(typeof(MenuItem)) is Style miStyle) mi.Style = miStyle;
            mi.Click += (_, _) => onClick();
            menu.Items.Add(mi);
        }

        bool canCall = mix is not null && mapping is { Enabled: true } && SiteIntegrationIdValidator.IsValid(mapping.SiteServerId);
        AddItem("Testar associação", canCall, () =>
        {
            if (mix is null) return;
            _ = RunBusyAsync(async () => testInstanceAsync is not null
                ? await testInstanceAsync(mix.Id, instanceId, CancellationToken.None)
                : await testSiteAsync(mix.Id, CancellationToken.None));
        });
        AddItem("Sincronizar servidor", canCall, () =>
        {
            if (mix is null) return;
            _ = RunBusyAsync(async () => syncInstanceNowAsync is not null
                ? await syncInstanceNowAsync(mix.Id, instanceId, CancellationToken.None)
                : await syncSiteNowAsync(mix.Id, CancellationToken.None));
        });
        AddItem("Recuperar sincronização", mix is not null && recoverSiteSyncAsync is not null, () =>
        {
            if (mix is null || recoverSiteSyncAsync is null) return;
            _ = RunBusyAsync(() => recoverSiteSyncAsync(mix.Id, CancellationToken.None));
        });
        menu.Items.Add(new Separator());
        AddItem("Consultar diagnóstico", mapping is not null, () => ShowInstanceDiagnosticDialog(instanceName, mapping));

        if (mapping is not null && SiteIntegrationErrorCatalog.IsArchivedError(mapping.LastErrorCode, mapping.LastError))
            AddItem("Abrir Painel DEV", true, () => OpenUrlSafely(MixCs2Defaults.DevPanelUrl));

        anchor.ContextMenu = menu;
        menu.PlacementTarget = anchor;
        menu.IsOpen = true;
    }

    private void ShowInstanceDiagnosticDialog(string instanceName, SiteInstanceMappingDto? mapping)
    {
        if (mapping is null) return;
        var win = new Window
        {
            Owner = Window.GetWindow(this),
            Title = $"Diagnóstico de sincronização · {instanceName}",
            Width = 540,
            Height = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Res("BgPrimary", BrushMutedBg),
            Foreground = Res("TextPrimary", Brushes.White),
            FontFamily = new FontFamily("Segoe UI")
        };
        ModalWindowHelper.ApplyStandardModalBehavior(win);

        string details =
            $"Instância: {instanceName} ({mapping.ManagerInstanceId})\n" +
            $"ID Dotrak: {(mapping.SiteServerId > 0 ? mapping.SiteServerId.ToString() : "Não associado")}\n" +
            $"Estado publicado: {mapping.LastSentStatus}\n" +
            $"Último IP:porta: {mapping.LastSentEndpoint}\n" +
            $"Última sequência aceite: {(mapping.LastAcceptedSequence?.ToString() ?? "—")}\n" +
            $"Última confirmação: {FormatRelativeTime(mapping.LastConfirmedAtUtc)}\n" +
            $"Código do erro: {mapping.LastErrorCode ?? "—"}\n" +
            $"Detalhe técnico: {mapping.LastTechnicalDetail ?? mapping.LastReason ?? "Sem falhas técnicas registadas."}";

        var closeBtn = new Button { Content = "Fechar", Padding = new Thickness(14, 6, 14, 6), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0), IsCancel = true };
        closeBtn.Click += (_, _) => win.Close();

        var stack = new StackPanel { Margin = new Thickness(16) };
        stack.Children.Add(new TextBox
        {
            Text = details,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            Height = 200,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        stack.Children.Add(closeBtn);
        win.Content = stack;
        win.ShowDialog();
    }

    private void RenderHistory(SiteIntegrationDto? site)
    {
        if (site is null || site.History.Count == 0)
        {
            HistorySummaryHeaderText.Text = "Histórico de sincronização";
            HistoryCaptionText.Text = "Sem eventos registados.";
            HistoryList.ItemsSource = Array.Empty<SiteHistoryRowViewModel>();
            lastRenderedHistoryKey = string.Empty;
            return;
        }

        string key = $"{site.Id}:{site.History.Count}:{site.History[0].TimestampUtc.UtcTicks}:{site.History[0].Succeeded}:{site.History[0].Action}";
        if (key == lastRenderedHistoryKey) return;
        lastRenderedHistoryKey = key;

        var rows = SiteSyncHistorySummarizer.Summarize(site.History, 5);
        HistorySummaryHeaderText.Text = $"Histórico de sincronização ({site.History.Count})";
        HistoryCaptionText.Text = $"A mostrar os {rows.Count} eventos mais recentes (heartbeats consecutivos agrupados).";
        HistoryList.ItemsSource = rows.Select(h => new SiteHistoryRowViewModel(
            h.Action,
            h.Summary,
            h.LatestTimestampUtc.LocalDateTime.ToString("dd/MM HH:mm:ss"),
            h.IsWarning ? BrushWarning : (h.Succeeded ? BrushSuccess : BrushError),
            h.IsWarning ? BrushWarningBg : (h.Succeeded ? BrushSuccessBg : BrushErrorBg))).ToArray();
    }

    private void RenderCustomSites(IReadOnlyList<SiteIntegrationDto> customSites)
    {
        CustomSitesPanel.Children.Clear();
        CustomSitesHeader.Visibility = customSites.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var site in customSites)
        {
            var dock = new DockPanel { LastChildFill = true };
            var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(btns, Dock.Right);

            var testBtn = new Button { Content = "Testar", Padding = new Thickness(9, 4, 9, 4), FontSize = 11.5, Margin = new Thickness(0, 0, 6, 0) };
            testBtn.Click += (_, _) => _ = RunBusyAsync(() => testSiteAsync(site.Id, CancellationToken.None));
            var editBtn = new Button { Content = "Editar", Padding = new Thickness(9, 4, 9, 4), FontSize = 11.5, Margin = new Thickness(0, 0, 6, 0) };
            editBtn.Click += (_, _) => OpenCustomSiteDialog(site);
            var delBtn = new Button { Content = "Remover", Padding = new Thickness(9, 4, 9, 4), FontSize = 11.5 };
            if (TryFindResource("DangerButton") is Style db) delBtn.Style = db;
            delBtn.Click += (_, _) =>
            {
                if (MessageBox.Show(Window.GetWindow(this), $"Remover a integração '{site.Name}'?", "Confirmar remoção", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                    _ = RunBusyAsync(() => deleteSiteAsync(site.Id, CancellationToken.None));
            };
            btns.Children.Add(testBtn);
            btns.Children.Add(editBtn);
            btns.Children.Add(delBtn);
            dock.Children.Add(btns);

            var info = new StackPanel();
            info.Children.Add(new TextBlock { Text = $"{site.Name} · {site.ConnectionStatusLabel}", FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = Res("TextPrimary", Brushes.White) });
            info.Children.Add(new TextBlock { Text = $"{site.PublishedInstancesCount} servidor(es) · Última: {FormatRelativeTime(site.LastSyncAtUtc)}", FontSize = 11, Foreground = Res("TextSecondary", BrushMuted) });
            dock.Children.Add(info);

            CustomSitesPanel.Children.Add(new Border
            {
                Background = Res("BgCard", BrushMutedBg),
                BorderBrush = Res("BorderDefault", BrushBorder),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 0, 0, 6),
                Child = dock
            });
        }
    }

    private void OnMixEnableSwitchClick(object sender, RoutedEventArgs e)
    {
        var mix = GetMixCs2Site();
        if (mix is null) return;
        bool wantEnabled = MixEnableSwitch.IsChecked == true;
        if (wantEnabled && !mix.HasCredential)
        {
            MixEnableSwitch.IsChecked = false;
            ShowFeedback("Configure a credencial nas configurações avançadas (⚙) antes de ativar a integração.", isError: true);
            OnMixAdvancedClick(sender, e);
            return;
        }

        var req = new SaveSiteIntegrationRequest(
            mix.Id,
            mix.Name,
            mix.ApiUrl,
            mix.InstallationId,
            NewCredential: null,
            Enabled: wantEnabled,
            IsPaused: !wantEnabled,
            mix.HealthRule,
            mix.HeartbeatIntervalSeconds,
            mix.Mappings.Select(m => new SiteInstanceMappingInput(m.ManagerInstanceId, m.SiteServerId, m.Enabled)).ToArray());

        _ = RunBusyAsync(() => saveSiteAsync(req, CancellationToken.None));
    }

    private void OnMixAdvancedClick(object sender, RoutedEventArgs e)
    {
        var mix = GetMixCs2Site();
        if (mix is null) return;

        var dlg = new SiteIntegrationAdvancedDialog(
            Window.GetWindow(this),
            mix,
            currentSnapshot?.DefaultHeartbeatTimeoutSeconds ?? MixCs2Defaults.HeartbeatTimeoutSeconds,
            validateAndUpdateCredentialAsync,
            recoverSiteSyncAsync);
        bool? saved = dlg.ShowDialog();
        if (saved == true && dlg.ResultSaveRequest is { } req)
            _ = RunBusyAsync(() => saveSiteAsync(req, CancellationToken.None));
        else if (dlg.SettingsChangedExternally)
            _ = RefreshAsync();
    }

    private void OnMixTestClick(object sender, RoutedEventArgs e)
    {
        var mix = GetMixCs2Site();
        if (mix is not null)
            _ = RunBusyAsync(() => testSiteAsync(mix.Id, CancellationToken.None));
    }

    private void OnMixSyncClick(object sender, RoutedEventArgs e)
    {
        var mix = GetMixCs2Site();
        if (mix is not null)
            _ = RunBusyAsync(() => syncSiteNowAsync(mix.Id, CancellationToken.None));
    }

    private void OnSaveChangesClick(object sender, RoutedEventArgs e)
    {
        var mix = GetMixCs2Site();
        if (mix is null) return;
        if (!ValidateRowsInline(showErrors: true)) return;

        var mappings = new List<SiteInstanceMappingInput>();
        foreach (var r in editableRows)
        {
            int.TryParse(r.IdBox.Text.Trim(), out int siteId);
            bool en = r.SyncSwitch.IsChecked == true && SiteIntegrationIdValidator.IsValid(siteId);
            mappings.Add(new SiteInstanceMappingInput(r.InstanceId, siteId, en));
        }

        var req = new SaveSiteIntegrationRequest(
            mix.Id,
            mix.Name,
            mix.ApiUrl,
            mix.InstallationId,
            NewCredential: null,
            mix.Enabled,
            mix.IsPaused,
            mix.HealthRule,
            mix.HeartbeatIntervalSeconds,
            mappings);

        isDirty = false;
        SaveChangesBtn.Visibility = Visibility.Collapsed;
        _ = RunBusyAsync(() => saveSiteAsync(req, CancellationToken.None));
    }

    private void OnViewFullHistoryClick(object sender, RoutedEventArgs e)
    {
        var mix = GetMixCs2Site();
        if (mix is null) return;
        var dlg = new SiteSyncHistoryDialog(Window.GetWindow(this), mix.Name, mix.History);
        dlg.ShowDialog();
    }

    private void OnAddCustomSiteClick(object sender, RoutedEventArgs e) => OpenCustomSiteDialog(null);

    private void OpenCustomSiteDialog(SiteIntegrationDto? existing)
    {
        var opts = panel.AllInstances.Where(i => i.IsProfileMode)
            .Select(i => new IntegrationInstanceOption(i.Data.Id, i.Data.Name, i.Data.Port)).ToArray();
        var dlg = new SiteIntegrationDialog(Window.GetWindow(this), opts, existing, suggestedName: existing?.Name ?? "Site personalizado", suggestedUrl: existing?.ApiUrl ?? "https://");
        if (dlg.ShowDialog() == true && dlg.ResultRequest is { } req)
            _ = RunBusyAsync(() => saveSiteAsync(req, CancellationToken.None));
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void DismissFeedbackClick(object sender, RoutedEventArgs e) => FeedbackBanner.Visibility = Visibility.Collapsed;

    private async Task RunBusyAsync(Func<Task<SiteSyncActionResultDto>> action)
    {
        if (busy || disposed) return;
        busy = true;
        try
        {
            var res = await action();
            if (!disposed)
            {
                if (res.Snapshot is not null)
                    ApplySnapshot(res.Snapshot);
                ShowFeedback(res.Message, isError: !res.Succeeded);
            }
        }
        catch (Exception ex)
        {
            if (!disposed)
                ShowFeedback($"Falha na operação: {ex.Message}", isError: true);
        }
        finally
        {
            busy = false;
            ActiveOperationCompleted?.Invoke();
        }
    }

    private void ShowFeedback(string text, bool isError)
    {
        FeedbackText.Text = text;
        FeedbackBanner.BorderBrush = isError ? BrushError : BrushSuccess;
        FeedbackBanner.Background = isError ? BrushErrorBg : BrushSuccessBg;
        FeedbackBanner.Visibility = Visibility.Visible;
    }

    private static string FormatRelativeTime(DateTimeOffset? utc)
    {
        if (!utc.HasValue) return "—";
        var diff = DateTimeOffset.UtcNow - utc.Value;
        if (diff.TotalSeconds < 5) return "Agora mesmo";
        if (diff.TotalSeconds < 60) return $"Há {(int)diff.TotalSeconds}s";
        if (diff.TotalMinutes < 60) return $"Há {(int)diff.TotalMinutes} min";
        if (diff.TotalHours < 24) return $"Há {(int)diff.TotalHours} h";
        return utc.Value.LocalDateTime.ToString("dd/MM HH:mm");
    }

    private static string FormatRelativeCountdown(DateTimeOffset targetUtc)
    {
        var diff = targetUtc - DateTimeOffset.UtcNow;
        if (diff.TotalSeconds <= 1) return "Em breve";
        if (diff.TotalSeconds < 60) return $"Em {(int)diff.TotalSeconds}s";
        return $"Em {(int)diff.TotalMinutes} min";
    }

    private static void OpenUrlSafely(string url)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch { }
    }

    private Brush Res(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    public void Dispose()
    {
        disposed = true;
    }
}
