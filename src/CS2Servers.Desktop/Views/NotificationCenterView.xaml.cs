using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Contracts;

namespace CS2Servers.Desktop.Views;

public sealed record NotificationListItemView(
    string Id,
    string Title,
    string Description,
    string CategoryLabel,
    Brush CategoryBrush,
    string ResolutionLabel,
    Brush ResolutionBrush,
    Visibility ResolutionVisibility,
    string OccurrenceBadge,
    Visibility OccurrenceVisibility,
    string MetadataLine,
    string? TargetModule,
    Visibility OpenModuleVisibility,
    bool CanMarkRead,
    bool CanArchive,
    NotificationItemDto Raw);

public partial class NotificationCenterView : UserControl
{
    private NotificationQueryRequest currentQuery = new(PageSize: 80);

    public NotificationCenterView()
    {
        InitializeComponent();
    }

    public event Func<NotificationQueryRequest, Task>? QueryRequested;
    public event Func<string, Task>? MarkReadRequested;
    public event Func<Task>? MarkAllReadRequested;
    public event Func<string, Task>? ArchiveRequested;
    public event Action<string>? OpenModuleRequested;
    public event Action? CloseRequested;

    public NotificationQueryRequest CurrentQuery => currentQuery;

    public void ApplyResponse(NotificationQueryResponse response)
    {
        SummaryBadgeText.Text = $"{response.UnreadCount} não lidas · {response.ActiveCriticalCount} críticas";

        var items = response.Items.Select(MapView).ToArray();
        NotificationsList.ItemsSource = items;
        EmptyStatePanel.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private NotificationListItemView MapView(NotificationItemDto n)
    {
        Brush catBrush = n.Category switch
        {
            NotificationCategory.Critical or NotificationCategory.Error => ResolveBrush("StatusError"),
            NotificationCategory.Warning => ResolveBrush("StatusWarning"),
            NotificationCategory.Success => ResolveBrush("StatusSuccess"),
            _ => ResolveBrush("AccentPrimary")
        };

        Brush resBrush = n.ResolutionState == AlertResolutionState.Active
            ? ResolveBrush("StatusWarning")
            : ResolveBrush("StatusSuccess");

        string resLabel = n.ResolutionState switch
        {
            AlertResolutionState.Active => "Ativo",
            AlertResolutionState.Resolved => "Resolvido",
            _ => ""
        };

        string readLabel = n.IsRead ? "Lida" : "Não lida";
        string comp = string.IsNullOrWhiteSpace(n.InstanceOrComponentId) ? "Sistema" : n.InstanceOrComponentId;
        string meta = $"{n.Source} · {comp} · {readLabel} · Última: {n.LastOccurrenceUtc.ToLocalTime():dd/MM HH:mm:ss} · Corr: {n.CorrelationId}";

        return new NotificationListItemView(
            n.Id,
            n.Title,
            n.Description,
            n.Category.ToString(),
            catBrush,
            resLabel,
            resBrush,
            n.ResolutionState == AlertResolutionState.NotApplicable ? Visibility.Collapsed : Visibility.Visible,
            $"{n.OccurrenceCount}x",
            n.OccurrenceCount > 1 ? Visibility.Visible : Visibility.Collapsed,
            meta,
            n.TargetModule,
            string.IsNullOrWhiteSpace(n.TargetModule) ? Visibility.Collapsed : Visibility.Visible,
            !n.IsRead,
            !n.IsArchived,
            n);
    }

    private Brush ResolveBrush(string key) =>
        TryFindResource(key) is Brush b ? b : Brushes.LightGray;

    private void RebuildQuery()
    {
        NotificationCategory? cat = null;
        if ((CategoryCombo?.SelectedItem as ComboBoxItem)?.Tag is string cTag && cTag != "All" &&
            Enum.TryParse<NotificationCategory>(cTag, out var parsedCat))
        {
            cat = parsedCat;
        }

        NotificationSource? src = null;
        if ((SourceCombo?.SelectedItem as ComboBoxItem)?.Tag is string sTag && sTag != "All" &&
            Enum.TryParse<NotificationSource>(sTag, out var parsedSrc))
        {
            src = parsedSrc;
        }

        currentQuery = new NotificationQueryRequest(
            Category: cat,
            Source: src,
            UnreadOnly: UnreadOnlyCheck?.IsChecked == true,
            IncludeArchived: IncludeArchivedCheck?.IsChecked == true,
            SearchText: string.IsNullOrWhiteSpace(SearchBox?.Text) ? null : SearchBox.Text.Trim(),
            Page: 1,
            PageSize: 80);
    }

    private async void OnFilterChanged(object sender, RoutedEventArgs e)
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

    private async void OnArchiveItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id } && ArchiveRequested is not null)
            await ArchiveRequested(id);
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
            DetailsText.Text = "Selecione uma notificação acima para ver correlação, ocorrências e estado de resolução.";
            return;
        }

        var n = item.Raw;
        DetailsText.Text =
            $"ID: {n.Id} | Correlação: {n.CorrelationId} | Deduplicação: {n.DeduplicationKey}\n" +
            $"Origem: {n.Source} | Categoria: {n.Category} | Lida: {n.IsRead} | Arquivada: {n.IsArchived}\n" +
            $"Estado de resolução: {n.ResolutionState} | Ocorrências: {n.OccurrenceCount}\n" +
            $"Primeira: {n.FirstOccurrenceUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss} | Última: {n.LastOccurrenceUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss}\n" +
            (n.ResolvedAtUtc.HasValue ? $"Resolvido em: {n.ResolvedAtUtc.Value.ToLocalTime():dd/MM/yyyy HH:mm:ss}\n" : "") +
            $"Descrição: {n.Description}";
    }
}
