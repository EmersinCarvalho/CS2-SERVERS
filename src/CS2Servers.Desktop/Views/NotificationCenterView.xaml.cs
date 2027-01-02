using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Contracts;

namespace CS2Servers.Desktop.Views;

public sealed record NotificationListItemView(
    string Id,
    string Title,
    string SourceLine,
    string Description,
    string IconGlyph,
    Brush AccentBrush,
    Brush CardBorderBrush,
    string StateBadgeLabel,
    Brush StateBadgeFg,
    Brush StateBadgeBg,
    Visibility StateBadgeVisibility,
    string OccurrenceBadge,
    Brush OccurrenceFg,
    Brush OccurrenceBg,
    Visibility OccurrenceVisibility,
    string RelativeTimeText,
    string? TargetModule,
    string OpenModuleLabel,
    Visibility OpenModuleVisibility,
    Visibility MarkReadVisibility,
    NotificationItemDto Raw);

public partial class NotificationCenterView : UserControl
{
    private static readonly SolidColorBrush BrushSuccess = Freeze(0x34, 0xD3, 0x99);
    private static readonly SolidColorBrush BrushSuccessBg = Freeze(0x1F, 0x34, 0xD3, 0x99);
    private static readonly SolidColorBrush BrushInfo = Freeze(0x60, 0xA5, 0xFA);
    private static readonly SolidColorBrush BrushInfoBg = Freeze(0x1F, 0x60, 0xA5, 0xFA);
    private static readonly SolidColorBrush BrushWarning = Freeze(0xFB, 0xBF, 0x24);
    private static readonly SolidColorBrush BrushWarningBg = Freeze(0x1F, 0xFB, 0xBF, 0x24);
    private static readonly SolidColorBrush BrushError = Freeze(0xF8, 0x71, 0x71);
    private static readonly SolidColorBrush BrushErrorBg = Freeze(0x1F, 0xF8, 0x71, 0x71);
    private static readonly SolidColorBrush BrushResolved = Freeze(0x94, 0xA3, 0xB8);
    private static readonly SolidColorBrush BrushResolvedBg = Freeze(0x1A, 0x94, 0xA3, 0xB8);
    private static readonly SolidColorBrush BrushBorderSubtle = Freeze(0x26, 0x33, 0x44);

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

    private NotificationQueryRequest currentQuery = new(PageSize: 80, StatusFilter: "All");
    private string selectedStatusFilter = "All";

    public NotificationCenterView()
    {
        InitializeComponent();
    }

    public event Func<NotificationQueryRequest, Task>? QueryRequested;
    public event Func<string, Task>? MarkReadRequested;
    public event Func<Task>? MarkAllReadRequested;
    public event Func<Task>? ClearResolvedRequested;
    public event Func<string, Task>? ArchiveRequested;
    public event Action<string>? OpenModuleRequested;
    public event Action? CloseRequested;

    public NotificationQueryRequest CurrentQuery => currentQuery;

    public void ApplyResponse(NotificationQueryResponse response)
    {
        UnreadBadgeText.Text = response.UnreadCount == 1 ? "1 não lida" : $"{response.UnreadCount} não lidas";
        int activeCount = response.ActiveProblemsCount > 0
            ? response.ActiveProblemsCount
            : (response.ActiveCriticalCount + response.ActiveErrorCount + response.ActiveWarningCount);
        ActiveProblemsText.Text = activeCount == 1 ? "1 problema ativo" : $"{activeCount} problemas ativos";
        ActiveProblemsBadge.Visibility = activeCount > 0 ? Visibility.Visible : Visibility.Collapsed;

        var items = response.Items.Select(MapView).ToArray();
        NotificationsList.ItemsSource = items;
        EmptyStatePanel.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static NotificationListItemView MapView(NotificationItemDto n)
    {
        bool isResolved = n.ResolutionState == AlertResolutionState.Resolved;

        var (glyph, accent, bg) = isResolved
            ? ("\uE73E", BrushResolved, BrushResolvedBg)
            : n.Category switch
            {
                NotificationCategory.Success => ("\uE73E", BrushSuccess, BrushSuccessBg),
                NotificationCategory.Info => ("\uE946", BrushInfo, BrushInfoBg),
                NotificationCategory.Warning => ("\uE7BA", BrushWarning, BrushWarningBg),
                _ => ("\uEA39", BrushError, BrushErrorBg)
            };

        string stateLabel = isResolved
            ? "Resolvida"
            : n.ResolutionState == AlertResolutionState.Active
                ? (n.IsRead ? "Ativa (lida)" : "Ativa")
                : (n.IsRead ? "Lida" : "Não lida");

        Brush borderBrush = !n.IsRead && !isResolved && n.Category >= NotificationCategory.Error
            ? BrushError
            : BrushBorderSubtle;

        string sourceName = !string.IsNullOrWhiteSpace(n.DisplaySourceName)
            ? n.DisplaySourceName!
            : (!string.IsNullOrWhiteSpace(n.InstanceOrComponentId) ? n.InstanceOrComponentId! : n.Source.ToString());

        string openLabel = (n.TargetModule ?? string.Empty) switch
        {
            "Integrations" => "Abrir integração",
            "Servers" => "Abrir servidores",
            "Extensions" => "Abrir plugins",
            "Backups" => "Abrir backups",
            "Automations" => "Abrir automações",
            "Settings" => "Abrir definições",
            _ => "Abrir"
        };

        string timeText = isResolved && n.ResolvedAtUtc.HasValue
            ? $"Resolvido {FormatRelative(n.ResolvedAtUtc.Value)}"
            : (n.OccurrenceCount > 1
                ? $"Última ocorrência {FormatRelative(n.LastOccurrenceUtc)}"
                : FormatRelative(n.LastOccurrenceUtc));

        return new NotificationListItemView(
            n.Id,
            n.Title,
            sourceName,
            n.Description,
            glyph,
            accent,
            borderBrush,
            stateLabel,
            accent,
            bg,
            Visibility.Visible,
            $"× {n.OccurrenceCount}",
            accent,
            bg,
            n.OccurrenceCount > 1 ? Visibility.Visible : Visibility.Collapsed,
            timeText,
            n.TargetModule,
            openLabel,
            string.IsNullOrWhiteSpace(n.TargetModule) ? Visibility.Collapsed : Visibility.Visible,
            !n.IsRead && !isResolved ? Visibility.Visible : Visibility.Collapsed,
            n);
    }

    private static string FormatRelative(DateTimeOffset utc)
    {
        var diff = DateTimeOffset.UtcNow - utc;
        if (diff.TotalSeconds < 10) return "agora mesmo";
        if (diff.TotalSeconds < 60) return $"há {(int)diff.TotalSeconds}s";
        if (diff.TotalMinutes < 60)
        {
            int mins = (int)diff.TotalMinutes;
            return mins == 1 ? "há 1 minuto" : $"há {mins} minutos";
        }
        if (diff.TotalHours < 24)
        {
            int hrs = (int)diff.TotalHours;
            return hrs == 1 ? "há 1 hora" : $"há {hrs} horas";
        }
        return utc.ToLocalTime().ToString("dd/MM HH:mm");
    }

    private void RebuildQuery()
    {
        currentQuery = new NotificationQueryRequest(
            UnreadOnly: selectedStatusFilter == "Unread",
            IncludeArchived: false,
            SearchText: string.IsNullOrWhiteSpace(SearchBox?.Text) ? null : SearchBox.Text.Trim(),
            Page: 1,
            PageSize: 80,
            StatusFilter: selectedStatusFilter);
    }

    private async void OnStatusFilterClick(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag })
            selectedStatusFilter = tag;
        RebuildQuery();
        if (QueryRequested is not null)
            await QueryRequested(currentQuery);
    }

    private async void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        RebuildQuery();
        if (QueryRequested is not null)
            await QueryRequested(currentQuery);
    }

    private async void OnMarkItemReadClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id } && MarkReadRequested is not null)
            await MarkReadRequested(id);
    }

    private async void OnMarkAllReadClick(object sender, RoutedEventArgs e)
    {
        if (MarkAllReadRequested is not null)
            await MarkAllReadRequested();
    }

    private async void OnClearResolvedClick(object sender, RoutedEventArgs e)
    {
        if (ClearResolvedRequested is not null)
            await ClearResolvedRequested();
    }

    private void OnViewDetailsClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: NotificationListItemView item })
        {
            NotificationsList.SelectedItem = item;
            DetailsExpander.IsExpanded = true;
        }
    }

    private void OnOpenModuleItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string target } && !string.IsNullOrWhiteSpace(target))
            OpenModuleRequested?.Invoke(target);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NotificationsList.SelectedItem is not NotificationListItemView item)
        {
            DetailsText.Text = "Selecione uma notificação acima para ver correlação, ocorrências e diagnóstico.";
            return;
        }

        var n = item.Raw;
        DetailsText.Text =
            $"ID: {n.Id} | Correlação: {n.CorrelationId}\n" +
            $"Chave: {n.DeduplicationKey}\n" +
            (string.IsNullOrWhiteSpace(n.ErrorCode) ? "" : $"Código: {n.ErrorCode}\n") +
            $"Origem: {n.Source} | Categoria: {n.Category} | Lida: {n.IsRead} | Estado: {n.ResolutionState}\n" +
            $"Ocorrências: {n.OccurrenceCount}\n" +
            $"Primeira: {n.FirstOccurrenceUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss} | Última: {n.LastOccurrenceUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss}\n" +
            (n.ResolvedAtUtc.HasValue ? $"Resolvido em: {n.ResolvedAtUtc.Value.ToLocalTime():dd/MM/yyyy HH:mm:ss}\n" : "") +
            $"Descrição: {n.Description}";
    }

    // Keep event used without compiler warning
    internal Task RequestArchiveAsync(string id) => ArchiveRequested is not null ? ArchiveRequested(id) : Task.CompletedTask;
}
