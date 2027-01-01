using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using CS2Servers.Contracts;
using CS2Servers.Core.Integrations;
using CS2Servers.Desktop.Services;

namespace CS2Servers.Desktop;

public sealed record FullSiteHistoryRowViewModel(
    string Action,
    string Summary,
    string TimestampText,
    string StatusCodeText,
    Brush BadgeFg,
    Brush BadgeBg,
    bool IsGrouped);

public sealed class SiteSyncHistoryDialog : Window
{
    private static readonly SolidColorBrush FallbackBg = Freeze(0x0B, 0x10, 0x18);
    private static readonly SolidColorBrush FallbackCard = Freeze(0x14, 0x1E, 0x2C);
    private static readonly SolidColorBrush FallbackInput = Freeze(0x0E, 0x16, 0x22);
    private static readonly SolidColorBrush FallbackBorder = Freeze(0x26, 0x33, 0x44);
    private static readonly SolidColorBrush FallbackText = Freeze(0xF1, 0xF5, 0xF9);
    private static readonly SolidColorBrush FallbackSecondary = Freeze(0x94, 0xA3, 0xB8);
    private static readonly SolidColorBrush FallbackTertiary = Freeze(0x64, 0x74, 0x8B);
    private static readonly SolidColorBrush BrushSuccess = Freeze(0x34, 0xD3, 0x99);
    private static readonly SolidColorBrush BrushSuccessBg = Freeze(0x1F, 0x34, 0xD3, 0x99);
    private static readonly SolidColorBrush BrushWarning = Freeze(0xFB, 0xBF, 0x24);
    private static readonly SolidColorBrush BrushWarningBg = Freeze(0x1F, 0xFB, 0xBF, 0x24);
    private static readonly SolidColorBrush BrushError = Freeze(0xF8, 0x71, 0x71);
    private static readonly SolidColorBrush BrushErrorBg = Freeze(0x1F, 0xF8, 0x71, 0x71);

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

    private Brush Res(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    private readonly IReadOnlyList<SiteSyncHistoryEntryDto> rawHistory;
    private readonly TextBox searchBox;
    private readonly ComboBox filterBox;
    private readonly CheckBox groupHeartbeatsCheck;
    private readonly TextBlock countText;
    private readonly ListBox historyListBox;
    private readonly TextBlock emptyText;

    public SiteSyncHistoryDialog(
        Window? owner,
        string siteName,
        IReadOnlyList<SiteSyncHistoryEntryDto> history)
    {
        rawHistory = history ?? [];
        if (owner is not null) Owner = owner;
        Title = $"Histórico completo · {siteName}";

        var workArea = SystemParameters.WorkArea;
        double maxW = Math.Max(600, workArea.Width - 48);
        double maxH = Math.Max(420, workArea.Height - 48);
        Width = Math.Min(820, maxW);
        Height = Math.Min(600, maxH);
        MinWidth = Math.Min(560, maxW);
        MinHeight = Math.Min(380, maxH);
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Background = Res("BgPrimary", FallbackBg);
        Foreground = Res("TextPrimary", FallbackText);
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13;
        ModalWindowHelper.ApplyStandardModalBehavior(this);

        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        header.Children.Add(new TextBlock
        {
            Text = $"Histórico completo · {siteName}",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = Res("TextPrimary", FallbackText)
        });
        countText = new TextBlock
        {
            FontSize = 12,
            Foreground = Res("TextSecondary", FallbackSecondary),
            Margin = new Thickness(0, 3, 0, 0)
        };
        AutomationProperties.SetAutomationId(countText, "FullHistoryCountText");
        header.Children.Add(countText);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        var controlsCard = new Border
        {
            Background = Res("BgCard", FallbackCard),
            BorderBrush = Res("BorderDefault", FallbackBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 10)
        };
        var controlsPanel = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };

        searchBox = new TextBox
        {
            Width = 230,
            Background = Res("BgInput", FallbackInput),
            Foreground = Res("TextPrimary", FallbackText),
            BorderBrush = Res("BorderDefault", FallbackBorder),
            CaretBrush = Brushes.White,
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 2, 8, 2),
            ToolTip = "Pesquisar por ação, resumo ou código HTTP"
        };
        AutomationProperties.SetAutomationId(searchBox, "FullHistorySearchBox");
        searchBox.TextChanged += (_, _) => ApplyFilter();

        filterBox = new ComboBox
        {
            Width = 175,
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 2, 12, 2)
        };
        filterBox.Items.Add(new ComboBoxItem { Content = "Todos os eventos", Tag = "all" });
        filterBox.Items.Add(new ComboBoxItem { Content = "Falhas e alterações", Tag = "changes" });
        filterBox.Items.Add(new ComboBoxItem { Content = "Apenas falhas", Tag = "failures" });
        filterBox.SelectedIndex = 0;
        AutomationProperties.SetAutomationId(filterBox, "FullHistoryFilterBox");
        filterBox.SelectionChanged += (_, _) => ApplyFilter();

        groupHeartbeatsCheck = new CheckBox
        {
            Content = "Agrupar heartbeats consecutivos",
            IsChecked = true,
            Foreground = Res("TextPrimary", FallbackText),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 2)
        };
        AutomationProperties.SetAutomationId(groupHeartbeatsCheck, "FullHistoryGroupCheck");
        groupHeartbeatsCheck.Checked += (_, _) => ApplyFilter();
        groupHeartbeatsCheck.Unchecked += (_, _) => ApplyFilter();

        controlsPanel.Children.Add(searchBox);
        controlsPanel.Children.Add(filterBox);
        controlsPanel.Children.Add(groupHeartbeatsCheck);
        controlsCard.Child = controlsPanel;
        Grid.SetRow(controlsCard, 1);
        root.Children.Add(controlsCard);

        var listHost = new Border
        {
            Background = Res("BgCard", FallbackCard),
            BorderBrush = Res("BorderDefault", FallbackBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6)
        };
        var listGrid = new Grid();

        historyListBox = new ListBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ItemTemplate = BuildItemTemplate()
        };
        ScrollViewer.SetCanContentScroll(historyListBox, true);
        ScrollViewer.SetHorizontalScrollBarVisibility(historyListBox, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(historyListBox, ScrollBarVisibility.Auto);
        VirtualizingPanel.SetIsVirtualizing(historyListBox, true);
        VirtualizingPanel.SetVirtualizationMode(historyListBox, VirtualizationMode.Recycling);
        AutomationProperties.SetAutomationId(historyListBox, "FullHistoryListBox");

        var itemStyle = new Style(typeof(ListBoxItem));
        itemStyle.Setters.Add(new Setter(PaddingProperty, new Thickness(0)));
        itemStyle.Setters.Add(new Setter(MarginProperty, new Thickness(0)));
        itemStyle.Setters.Add(new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        itemStyle.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        historyListBox.ItemContainerStyle = itemStyle;

        emptyText = new TextBlock
        {
            Text = "Nenhum evento corresponde ao filtro selecionado.",
            FontSize = 12,
            Foreground = Res("TextSecondary", FallbackSecondary),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };

        listGrid.Children.Add(historyListBox);
        listGrid.Children.Add(emptyText);
        listHost.Child = listGrid;
        Grid.SetRow(listHost, 2);
        root.Children.Add(listHost);

        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var closeBtn = new Button
        {
            Content = "Fechar",
            IsCancel = true,
            Padding = new Thickness(16, 6, 16, 6),
            MinWidth = 96
        };
        DockPanel.SetDock(closeBtn, Dock.Right);
        closeBtn.Click += (_, _) => Close();
        footer.Children.Add(closeBtn);
        footer.Children.Add(new TextBlock
        {
            Text = "Todos os registos preservados são mantidos localmente (até ao limite do histórico do site).",
            FontSize = 11,
            Foreground = Res("TextTertiary", FallbackTertiary),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 12, 0)
        });
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        Content = root;
        ApplyFilter();
    }

    private DataTemplate BuildItemTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BorderBrushProperty, Res("BorderSubtle", FallbackBorder));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(0, 0, 0, 1));
        border.SetValue(Border.PaddingProperty, new Thickness(8, 6, 8, 6));

        var dock = new FrameworkElementFactory(typeof(DockPanel));
        dock.SetValue(DockPanel.LastChildFillProperty, true);

        var timeBlock = new FrameworkElementFactory(typeof(TextBlock));
        timeBlock.SetValue(DockPanel.DockProperty, Dock.Right);
        timeBlock.SetBinding(TextBlock.TextProperty, new Binding(nameof(FullSiteHistoryRowViewModel.TimestampText)));
        timeBlock.SetValue(TextBlock.FontSizeProperty, 11.0);
        timeBlock.SetValue(TextBlock.FontFamilyProperty, new FontFamily("Consolas"));
        timeBlock.SetValue(TextBlock.ForegroundProperty, Res("TextTertiary", FallbackTertiary));
        timeBlock.SetValue(TextBlock.MarginProperty, new Thickness(10, 0, 0, 0));
        timeBlock.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        dock.AppendChild(timeBlock);

        var codeBlock = new FrameworkElementFactory(typeof(TextBlock));
        codeBlock.SetValue(DockPanel.DockProperty, Dock.Right);
        codeBlock.SetBinding(TextBlock.TextProperty, new Binding(nameof(FullSiteHistoryRowViewModel.StatusCodeText)));
        codeBlock.SetValue(TextBlock.FontSizeProperty, 10.5);
        codeBlock.SetValue(TextBlock.FontFamilyProperty, new FontFamily("Consolas"));
        codeBlock.SetValue(TextBlock.ForegroundProperty, Res("TextSecondary", FallbackSecondary));
        codeBlock.SetValue(TextBlock.MarginProperty, new Thickness(8, 0, 0, 0));
        codeBlock.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        dock.AppendChild(codeBlock);

        var badge = new FrameworkElementFactory(typeof(Border));
        badge.SetValue(DockPanel.DockProperty, Dock.Left);
        badge.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        badge.SetValue(Border.PaddingProperty, new Thickness(6, 2, 6, 2));
        badge.SetValue(Border.MarginProperty, new Thickness(0, 0, 10, 0));
        badge.SetValue(Border.VerticalAlignmentProperty, VerticalAlignment.Center);
        badge.SetBinding(Border.BackgroundProperty, new Binding(nameof(FullSiteHistoryRowViewModel.BadgeBg)));

        var badgeText = new FrameworkElementFactory(typeof(TextBlock));
        badgeText.SetBinding(TextBlock.TextProperty, new Binding(nameof(FullSiteHistoryRowViewModel.Action)));
        badgeText.SetValue(TextBlock.FontSizeProperty, 10.5);
        badgeText.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        badgeText.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(FullSiteHistoryRowViewModel.BadgeFg)));
        badge.AppendChild(badgeText);
        dock.AppendChild(badge);

        var summaryBlock = new FrameworkElementFactory(typeof(TextBlock));
        summaryBlock.SetBinding(TextBlock.TextProperty, new Binding(nameof(FullSiteHistoryRowViewModel.Summary)));
        summaryBlock.SetValue(TextBlock.FontSizeProperty, 12.0);
        summaryBlock.SetValue(TextBlock.ForegroundProperty, Res("TextPrimary", FallbackText));
        summaryBlock.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        summaryBlock.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        dock.AppendChild(summaryBlock);

        border.AppendChild(dock);
        return new DataTemplate(typeof(FullSiteHistoryRowViewModel)) { VisualTree = border };
    }

    public void ApplyFilter()
    {
        string term = (searchBox.Text ?? string.Empty).Trim();
        string mode = (filterBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        bool group = groupHeartbeatsCheck.IsChecked == true;

        IEnumerable<SiteSyncHistoryDisplayItem> items = group
            ? SiteSyncHistorySummarizer.Summarize(rawHistory)
            : rawHistory.Select(e => new SiteSyncHistoryDisplayItem(
                e.Action,
                e.Summary,
                e.TimestampUtc,
                e.TimestampUtc,
                e.Succeeded,
                e.Succeeded && (e.RejectedCount > 0 || e.StaleCount > 0),
                1,
                e.StatusCode));

        if (mode == "failures")
            items = items.Where(i => !i.Succeeded || i.IsWarning);
        else if (mode == "changes")
            items = items.Where(i => !i.Succeeded || i.IsWarning || !string.Equals(i.Action, "Heartbeat", StringComparison.OrdinalIgnoreCase));

        if (term.Length > 0)
        {
            items = items.Where(i =>
                i.Action.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                i.Summary.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                (i.StatusCode.HasValue && i.StatusCode.Value.ToString().Contains(term, StringComparison.Ordinal)));
        }

        var rows = items.Select(i =>
        {
            var (fg, bg) = !i.Succeeded
                ? (BrushError, BrushErrorBg)
                : (i.IsWarning ? (BrushWarning, BrushWarningBg) : (BrushSuccess, BrushSuccessBg));

            string ts = i.GroupedCount > 1
                ? $"{i.EarliestTimestampUtc.LocalDateTime:dd/MM HH:mm}–{i.LatestTimestampUtc.LocalDateTime:HH:mm}"
                : i.LatestTimestampUtc.LocalDateTime.ToString("dd/MM HH:mm:ss");

            return new FullSiteHistoryRowViewModel(
                i.Action,
                i.Summary,
                ts,
                i.StatusCode.HasValue ? $"HTTP {i.StatusCode.Value}" : "",
                fg,
                bg,
                i.GroupedCount > 1);
        }).ToArray();

        historyListBox.ItemsSource = rows;
        emptyText.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        countText.Text = rawHistory.Count == 0
            ? "Sem registos de sincronização preservados."
            : (group
                ? $"{rows.Length} linha(s) visível(eis) · {rawHistory.Count} registo(s) preservado(s)"
                : $"{rows.Length} de {rawHistory.Count} registo(s) preservado(s)");
    }
}
