using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Core.Extensions;
using CS2Servers.Desktop.Services;

namespace CS2Servers.Desktop;

public sealed class PluginUpdateQueueDialog : Window
{
    private readonly PluginAutoUpdateService? autoUpdateService;
    private readonly Func<CancellationToken, Task> onActionCompleted;
    private readonly IReadOnlyList<ExtensionHistoryEntry> operationHistory;

    private readonly TextBlock priorityAlertBanner = new() { Foreground = FallbackError, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 8) };
    private readonly TextBlock settingsSummaryText = new() { FontSize = 12, Foreground = FallbackSecondary, TextWrapping = TextWrapping.Wrap };
    private readonly ListBox queueList = new() { MinHeight = 200 };
    private readonly ListBox quarantineList = new() { MinHeight = 200 };
    private readonly ListBox historyList = new() { MinHeight = 200 };
    private readonly ListBox opHistoryList = new() { MinHeight = 200 };
    private readonly TextBox opHistorySearchBox = new() { Margin = new Thickness(0, 0, 0, 8), Padding = new Thickness(8, 6, 8, 6) };

    private readonly Button applyNowBtn = new() { Content = "Aplicar selecionada agora", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 8, 8, 0), IsEnabled = false };
    private readonly Button cancelItemBtn = new() { Content = "Cancelar pendente", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 8, 8, 0), IsEnabled = false };
    private readonly Button refreshBtn = new() { Content = "Atualizar", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 8, 0, 0) };
    private readonly Button reauthBtn = new() { Content = "Autorizar nova tentativa", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 8, 0, 0), IsEnabled = false };

    private static Brush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static readonly Brush FallbackBg = Freeze(0x0B, 0x10, 0x18);
    private static readonly Brush FallbackCard = Freeze(0x14, 0x1E, 0x2C);
    private static readonly Brush FallbackInput = Freeze(0x0E, 0x16, 0x22);
    private static readonly Brush FallbackBorder = Freeze(0x26, 0x33, 0x44);
    private static readonly Brush FallbackAccent = Freeze(0x5E, 0xEA, 0xD4);
    private static readonly Brush FallbackText = Freeze(0xF1, 0xF5, 0xF9);
    private static readonly Brush FallbackSecondary = Freeze(0x94, 0xA3, 0xB8);
    private static readonly Brush FallbackError = Freeze(0xF8, 0x71, 0x71);

    private Brush Res(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    public PluginUpdateQueueDialog(
        Window? owner,
        PluginAutoUpdateService? autoUpdateService,
        Func<CancellationToken, Task> onActionCompleted,
        IReadOnlyList<ExtensionHistoryEntry>? operationHistory = null)
    {
        this.autoUpdateService = autoUpdateService;
        this.onActionCompleted = onActionCompleted;
        this.operationHistory = operationHistory ?? [];

        if (owner is not null) Owner = owner;
        Title = "Fila de atualizações, quarentena e histórico";
        Width = 800;
        Height = 640;
        MinWidth = 520;
        MinHeight = 440;
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Background = Res("BgPrimary", FallbackBg);
        Foreground = Res("TextPrimary", FallbackText);
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13.5;
        ModalWindowHelper.ApplyStandardModalBehavior(this);

        if (TryFindResource("PrimaryButton") is Style primaryStyle)
        {
            applyNowBtn.Style = primaryStyle;
            reauthBtn.Style = primaryStyle;
        }

        AutomationProperties.SetAutomationId(queueList, "PluginUpdateQueueList");
        AutomationProperties.SetAutomationId(quarantineList, "PluginQuarantineList");
        AutomationProperties.SetAutomationId(historyList, "PluginUpdateHistoryList");
        AutomationProperties.SetAutomationId(opHistoryList, "ExtHistoryList");
        AutomationProperties.SetAutomationId(opHistorySearchBox, "ExtHistorySearchBox");
        AutomationProperties.SetAutomationId(applyNowBtn, "QueueApplyNowBtn");
        AutomationProperties.SetAutomationId(cancelItemBtn, "QueueCancelItemBtn");
        AutomationProperties.SetAutomationId(reauthBtn, "QuarantineReauthBtn");

        StyleListBox(queueList);
        StyleListBox(quarantineList);
        StyleListBox(historyList);
        StyleListBox(opHistoryList);
        opHistorySearchBox.TextChanged += (_, _) => RefreshOperationHistory();
        Controls.TextBoxAssist.SetPlaceholder(opHistorySearchBox, "Pesquisar operação, componente ou mensagem…");

        queueList.SelectionChanged += (_, _) =>
        {
            bool actionable = queueList.SelectedItem is ListBoxItem { Tag: PluginUpdateQueueItem q } && !q.State.IsTerminal();
            applyNowBtn.IsEnabled = actionable;
            cancelItemBtn.IsEnabled = actionable;
        };
        quarantineList.SelectionChanged += (_, _) =>
        {
            reauthBtn.IsEnabled = quarantineList.SelectedItem is ListBoxItem { Tag: QuarantinedPluginVersion q } && !q.ManuallyReauthorized;
        };

        applyNowBtn.Click += async (_, _) => await ApplySelectedAsync();
        cancelItemBtn.Click += async (_, _) => await CancelSelectedAsync();
        refreshBtn.Click += (_, _) => RefreshLists();
        reauthBtn.Click += async (_, _) => await ReauthorizeSelectedAsync();

        var tabs = new TabControl { Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        if (TryFindResource("InstanceTabItem") is Style tabStyle)
            tabs.ItemContainerStyle = tabStyle;

        var qButtons = new StackPanel { Orientation = Orientation.Horizontal };
        qButtons.Children.Add(applyNowBtn);
        qButtons.Children.Add(cancelItemBtn);
        qButtons.Children.Add(refreshBtn);

        var qGrid = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        qGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        qGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(queueList, 0);
        Grid.SetRow(qButtons, 1);
        qGrid.Children.Add(queueList);
        qGrid.Children.Add(qButtons);
        tabs.Items.Add(new TabItem { Header = "Fila de atualizações", Content = qGrid });

        var quarGrid = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        quarGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        quarGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(quarantineList, 0);
        Grid.SetRow(reauthBtn, 1);
        quarGrid.Children.Add(quarantineList);
        quarGrid.Children.Add(reauthBtn);
        tabs.Items.Add(new TabItem { Header = "Quarentena", Content = quarGrid });

        var histGrid = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        histGrid.Children.Add(historyList);
        tabs.Items.Add(new TabItem { Header = "Histórico de atualizações", Content = histGrid });

        var opGrid = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        opGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        opGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(opHistorySearchBox, 0);
        Grid.SetRow(opHistoryList, 1);
        opGrid.Children.Add(opHistorySearchBox);
        opGrid.Children.Add(opHistoryList);
        tabs.Items.Add(new TabItem { Header = "Histórico geral", Content = opGrid });

        var headerCard = new Border
        {
            Background = Res("BgCard", FallbackCard),
            BorderBrush = Res("BorderDefault", FallbackBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 10),
            Child = new StackPanel
            {
                Children =
                {
                    priorityAlertBanner,
                    new TextBlock { Text = "Política ativa e agendamento", FontWeight = FontWeights.SemiBold, Foreground = Res("AccentPrimary", FallbackAccent), Margin = new Thickness(0, 0, 0, 4) },
                    settingsSummaryText
                }
            }
        };

        var closeBtn = new Button { Content = "Fechar", IsCancel = true, Padding = new Thickness(14, 7, 14, 7) };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        DockPanel.SetDock(headerCard, Dock.Top);
        footer.Children.Add(closeBtn);

        var root = new DockPanel { Margin = new Thickness(18) };
        root.Children.Add(footer);
        root.Children.Add(headerCard);
        root.Children.Add(tabs);
        Content = root;

        RefreshLists();
    }

    private void StyleListBox(ListBox lb)
    {
        lb.Background = Res("BgInput", FallbackInput);
        lb.BorderBrush = Res("BorderDefault", FallbackBorder);
        lb.BorderThickness = new Thickness(1);
        lb.Foreground = Res("TextPrimary", FallbackText);
        lb.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
    }

    private void RefreshOperationHistory()
    {
        opHistoryList.Items.Clear();
        string q = opHistorySearchBox.Text.Trim();
        var filtered = operationHistory.AsEnumerable().Reverse()
            .Where(h => q.Length == 0
                || h.Operation.Contains(q, StringComparison.OrdinalIgnoreCase)
                || h.Target.Contains(q, StringComparison.OrdinalIgnoreCase)
                || h.Message.Contains(q, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        foreach (var h in filtered)
        {
            opHistoryList.Items.Add(new ListBoxItem
            {
                Content = new TextBlock
                {
                    Text = $"[{h.TimestampUtc.LocalDateTime:g}] {h.Status} · {h.Operation} ({h.Target}) — {h.Message}",
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = FallbackText,
                    Margin = new Thickness(4)
                }
            });
        }
        if (filtered.Length == 0)
            opHistoryList.Items.Add(new ListBoxItem { IsEnabled = false, Foreground = FallbackSecondary, Content = "Nenhuma operação registada para esta pesquisa." });
    }

    private void RefreshLists()
    {
        RefreshOperationHistory();
        if (autoUpdateService is null)
        {
            priorityAlertBanner.Visibility = Visibility.Collapsed;
            settingsSummaryText.Text = "Serviço automático de atualização indisponível neste contexto. Utilize a aba 'Histórico geral' para consultar operações.";
            queueList.Items.Clear();
            queueList.Items.Add(new ListBoxItem { IsEnabled = false, Foreground = FallbackSecondary, Content = "Fila automática indisponível neste contexto." });
            quarantineList.Items.Clear();
            quarantineList.Items.Add(new ListBoxItem { IsEnabled = false, Foreground = FallbackSecondary, Content = "Sem itens em quarentena." });
            historyList.Items.Clear();
            historyList.Items.Add(new ListBoxItem { IsEnabled = false, Foreground = FallbackSecondary, Content = "Sem histórico automático disponível." });
            return;
        }
        var doc = autoUpdateService.GetSnapshot();
        if (!string.IsNullOrWhiteSpace(doc.Settings.PriorityAlert))
        {
            priorityAlertBanner.Text = "ALERTA PRIORITÁRIO: " + doc.Settings.PriorityAlert;
            priorityAlertBanner.Visibility = Visibility.Visible;
        }
        else
        {
            priorityAlertBanner.Visibility = Visibility.Collapsed;
        }

        string last = doc.Settings.LastCheckUtc?.LocalDateTime.ToString("g") ?? "Nunca";
        string next = doc.Settings.NextCheckUtc?.LocalDateTime.ToString("g") ?? "—";
        settingsSummaryText.Text =
            $"Intervalo periódico: {doc.Settings.CheckIntervalMinutes} min · Última verificação: {last} · Próxima: {next}\n" +
            $"Regra padrão: atualizar apenas com servidores parados ou vazios confirmados ({(doc.Settings.OnlyUpdateWhenEmptyOrStopped ? "Ativa" : "Desativada")})." +
            (string.IsNullOrWhiteSpace(doc.Settings.LastCheckSummary) ? "" : $"\nResumo: {doc.Settings.LastCheckSummary}");

        queueList.Items.Clear();
        foreach (var q in doc.Queue.AsEnumerable().Reverse())
        {
            string scopeTag = !string.IsNullOrWhiteSpace(q.ScopeLabel) ? $" [{q.ScopeLabel}]" : "";
            string reason = !string.IsNullOrWhiteSpace(q.DeferReason) ? $" · Adiamento: {q.DeferReason}"
                : (!string.IsNullOrWhiteSpace(q.LastError) ? $" · Nota: {q.LastError}" : "");
            string retry = q.NextAttemptUtc.HasValue ? $" · Próx. tentativa: {q.NextAttemptUtc.Value.LocalDateTime:g}" : "";
            queueList.Items.Add(new ListBoxItem
            {
                Tag = q,
                Content = new TextBlock
                {
                    Text = $"[{q.State.ToDisplayLabel()}]{scopeTag} {q.PluginName}: v{q.CurrentVersion} → v{q.TargetVersion} ({q.Policy}, {q.Origin}) · Tentativas: {q.AttemptCount}{reason}{retry}",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = FallbackText,
                    Margin = new Thickness(4)
                }
            });
        }
        if (doc.Queue.Count == 0)
            queueList.Items.Add(new ListBoxItem { IsEnabled = false, Foreground = FallbackSecondary, Content = "Nenhuma atualização registada na fila." });

        quarantineList.Items.Clear();
        foreach (var q in doc.Quarantine.AsEnumerable().Reverse())
        {
            string scopeTag = !string.IsNullOrWhiteSpace(q.ScopeLabel) ? $" [{q.ScopeLabel}]" : "";
            string hash = !string.IsNullOrWhiteSpace(q.PackageSha256) && q.PackageSha256.Length >= 12 ? q.PackageSha256[..12] + "…" : "—";
            string reauth = q.ManuallyReauthorized ? " [Reautorizada]" : " [Bloqueada]";
            quarantineList.Items.Add(new ListBoxItem
            {
                Tag = q,
                Content = new TextBlock
                {
                    Text = $"{q.PluginName}{scopeTag} v{q.Version}{reauth} · {q.QuarantinedAtUtc.LocalDateTime:g} · SHA {hash}\nMotivo: {q.Reason} · Rollback: {q.RollbackResult}",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = FallbackText,
                    Margin = new Thickness(4)
                }
            });
        }
        if (doc.Quarantine.Count == 0)
            quarantineList.Items.Add(new ListBoxItem { IsEnabled = false, Foreground = FallbackSecondary, Content = "Nenhuma versão em quarentena." });

        historyList.Items.Clear();
        foreach (var h in doc.History.AsEnumerable().Reverse())
        {
            string scopeTag = !string.IsNullOrWhiteSpace(h.ScopeLabel) ? $" [{h.ScopeLabel}]" : "";
            string hash = !string.IsNullOrWhiteSpace(h.PackageSha256) && h.PackageSha256.Length >= 12 ? h.PackageSha256[..12] + "…" : "—";
            string inst = h.AffectedInstanceIds.Count == 0 ? "nenhuma (parados)" : string.Join(", ", h.AffectedInstanceIds);
            string rb = h.RollbackTriggered ? $" · Rollback: {h.RollbackResult}" : "";
            string fail = !string.IsNullOrWhiteSpace(h.FailureReason) ? $" · Motivo: {h.FailureReason}" : "";
            historyList.Items.Add(new ListBoxItem
            {
                Tag = h,
                Content = new TextBlock
                {
                    Text = $"[{h.TimestampUtc.LocalDateTime:g}]{scopeTag} {h.PluginName} v{h.PreviousVersion} → v{h.TargetVersion} ({h.Origin}, {h.Duration.TotalSeconds:0.0}s) · {h.Result} · Instâncias: {inst} · SHA {hash}{rb}{fail}",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = FallbackText,
                    Margin = new Thickness(4)
                }
            });
        }
        if (doc.History.Count == 0)
            historyList.Items.Add(new ListBoxItem { IsEnabled = false, Foreground = FallbackSecondary, Content = "Sem histórico de atualizações automáticas/manuais ainda." });
    }

    private async Task ApplySelectedAsync()
    {
        if (autoUpdateService is null) return;
        if (queueList.SelectedItem is not ListBoxItem { Tag: PluginUpdateQueueItem q }) return;
        if (MessageBox.Show(this,
                $"Aplicar manualmente a atualização '{q.PluginName}' (v{q.CurrentVersion} → v{q.TargetVersion})? As instâncias ativas na base partilhada serão paradas temporariamente e reiniciadas após validação RCON.",
                "Aplicar atualização", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        applyNowBtn.IsEnabled = cancelItemBtn.IsEnabled = false;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await autoUpdateService.ApplyBatchAsync([q.Id], forceManualApply: true, cts.Token);
            await onActionCompleted(cts.Token);
            RefreshLists();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Atualização", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task CancelSelectedAsync()
    {
        if (autoUpdateService is null) return;
        if (queueList.SelectedItem is not ListBoxItem { Tag: PluginUpdateQueueItem q }) return;
        await autoUpdateService.CancelQueueItemAsync(q.Id);
        await onActionCompleted(CancellationToken.None);
        RefreshLists();
    }

    private async Task ReauthorizeSelectedAsync()
    {
        if (autoUpdateService is null) return;
        if (quarantineList.SelectedItem is not ListBoxItem { Tag: QuarantinedPluginVersion q }) return;
        await autoUpdateService.ClearQuarantineAsync(q.PluginId, q.Version);
        await onActionCompleted(CancellationToken.None);
        RefreshLists();
    }
}
