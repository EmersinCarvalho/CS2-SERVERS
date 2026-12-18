using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using CS2Servers.Contracts;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.Services;

namespace CS2Servers.Desktop.Views;

public sealed record HistoryListItemView(
    string TimestampDisplay,
    string Component,
    string EventType,
    string TargetAndVersion,
    string Outcome,
    string Details,
    UnifiedHistoryItemDto Raw);

public partial class HistoryView : UserControl, IModuleView
{
    private readonly Func<UnifiedHistoryQueryRequest, Task<UnifiedHistoryQueryResponse>> queryFunc;
    private readonly Func<HistoryExportRequest, Task<HistoryExportResponse>> exportFunc;
    private readonly Action<HistoryExportResponse> saveExportAction;

    private int currentPage = 1;
    private int totalPages = 1;
    private bool disposed;

    public HistoryView(
        Func<UnifiedHistoryQueryRequest, Task<UnifiedHistoryQueryResponse>> queryFunc,
        Func<HistoryExportRequest, Task<HistoryExportResponse>> exportFunc,
        Action<HistoryExportResponse> saveExportAction)
    {
        this.queryFunc = queryFunc;
        this.exportFunc = exportFunc;
        this.saveExportAction = saveExportAction;
        InitializeComponent();
    }

    public bool HasActiveOperation => false;
    public string ActiveOperationDescription => "";
    public event Action? ActiveOperationCompleted { add { } remove { } }

    public void OnNavigatedTo() => _ = RefreshAsync();
    public void OnNavigatedFrom() { }
    public void CancelActiveOperation() { }
    public void SaveUiState(ModuleUiStateCache cache)
    {
        cache.Save(NavSection.History, new ModuleUiState(
            SearchQuery: SearchBox.Text,
            FilterIndex: ComponentCombo.SelectedIndex,
            SecondaryFilterIndex: OriginCombo.SelectedIndex,
            SecondarySearchQuery: currentPage.ToString(CultureInfo.InvariantCulture)));
    }

    public void RestoreUiState(ModuleUiStateCache cache)
    {
        var st = cache.TryGet(NavSection.History);
        if (st is null) return;
        SearchBox.Text = st.SearchQuery;
        if (st.FilterIndex >= 0 && st.FilterIndex < ComponentCombo.Items.Count)
            ComponentCombo.SelectedIndex = st.FilterIndex;
        if (st.SecondaryFilterIndex >= 0 && st.SecondaryFilterIndex < OriginCombo.Items.Count)
            OriginCombo.SelectedIndex = st.SecondaryFilterIndex;
        if (int.TryParse(st.SecondarySearchQuery, out int page) && page >= 1)
            currentPage = page;
    }

    public void ApplyResponsiveLayout(double centralWidth, double centralHeight)
    {
        // Keep history list responsive without clipping controls on narrower panes.
        MinHeight = Math.Max(360, centralHeight - 24);
    }

    public UnifiedHistoryQueryRequest BuildCurrentFilter(int page)
    {
        DateTimeOffset? fromUtc = DateTime.TryParseExact(FromDateBox.Text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var fd)
            ? new DateTimeOffset(fd).ToUniversalTime()
            : null;
        DateTimeOffset? toUtc = DateTime.TryParseExact(ToDateBox.Text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var td)
            ? new DateTimeOffset(td.AddDays(1).AddTicks(-1)).ToUniversalTime()
            : null;

        string? component = (ComponentCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        string? origin = (OriginCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        int pageSize = int.TryParse((PageSizeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int ps) ? ps : 25;

        return new UnifiedHistoryQueryRequest(
            FromUtc: fromUtc,
            ToUtc: toUtc,
            Component: component == "Todos" ? null : component,
            InstanceId: string.IsNullOrWhiteSpace(InstanceBox.Text) ? null : InstanceBox.Text.Trim(),
            Outcome: string.IsNullOrWhiteSpace(OutcomeBox.Text) ? null : OutcomeBox.Text.Trim(),
            Origin: origin == "Todos" ? null : origin,
            Version: string.IsNullOrWhiteSpace(VersionBox.Text) ? null : VersionBox.Text.Trim(),
            SearchText: string.IsNullOrWhiteSpace(SearchBox.Text) ? null : SearchBox.Text.Trim(),
            Page: Math.Max(1, page),
            PageSize: pageSize);
    }

    public async Task RefreshAsync()
    {
        if (disposed) return;
        try
        {
            var resp = await queryFunc(BuildCurrentFilter(currentPage));
            if (disposed) return;
            ApplyResponse(resp);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            HistorySummaryText.Text = $"Indisponível: {ex.Message}";
        }
    }

    public void ApplyResponse(UnifiedHistoryQueryResponse resp)
    {
        currentPage = resp.Page;
        totalPages = resp.TotalPages;
        PageStatusText.Text = $"Página {resp.Page} de {resp.TotalPages} · {resp.TotalCount} registo(s)";
        PrevPageBtn.IsEnabled = resp.Page > 1;
        NextPageBtn.IsEnabled = resp.Page < resp.TotalPages;

        var rows = resp.Items.Select(x =>
        {
            string ver = !string.IsNullOrWhiteSpace(x.PreviousVersion) || !string.IsNullOrWhiteSpace(x.NewVersion)
                ? $" · {x.PreviousVersion ?? "?"} -> {x.NewVersion ?? "?"}"
                : "";
            string target = string.IsNullOrWhiteSpace(x.InstanceId) ? x.Origin : $"{x.Origin} · {x.InstanceId}";
            return new HistoryListItemView(
                x.TimestampUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss"),
                x.Component,
                x.EventType,
                target + ver,
                x.Outcome,
                x.Details,
                x);
        }).ToArray();

        HistoryList.ItemsSource = rows;
        EmptyStateText.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void OnApplyFilterClick(object sender, RoutedEventArgs e)
    {
        currentPage = 1;
        await RefreshAsync();
    }

    private async void OnResetFilterClick(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        FromDateBox.Text = "";
        ToDateBox.Text = "";
        InstanceBox.Text = "";
        OutcomeBox.Text = "";
        VersionBox.Text = "";
        ComponentCombo.SelectedIndex = 0;
        OriginCombo.SelectedIndex = 0;
        currentPage = 1;
        await RefreshAsync();
    }

    private async void OnPrevPageClick(object sender, RoutedEventArgs e)
    {
        if (currentPage > 1)
        {
            currentPage--;
            await RefreshAsync();
        }
    }

    private async void OnNextPageClick(object sender, RoutedEventArgs e)
    {
        if (currentPage < totalPages)
        {
            currentPage++;
            await RefreshAsync();
        }
    }

    private async void OnExportCsvClick(object sender, RoutedEventArgs e) => await ExportFormatAsync("csv");
    private async void OnExportJsonClick(object sender, RoutedEventArgs e) => await ExportFormatAsync("json");

    private async Task ExportFormatAsync(string format)
    {
        try
        {
            var exported = await exportFunc(new HistoryExportRequest(format, BuildCurrentFilter(1)));
            saveExportAction(exported);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            HistorySummaryText.Text = $"Falha ao exportar: {ex.Message}";
        }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HistoryList.SelectedItem is not HistoryListItemView row)
        {
            DetailText.Text = "Selecione uma operação para consultar versão anterior/nova, duração, correlação e origem.";
            return;
        }
        var x = row.Raw;
        string dur = x.DurationSeconds is double d ? $"{d:F1} s" : "Desconhecida";
        DetailText.Text =
            $"Data: {x.TimestampUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss} | Tipo: {x.EventType} | Origem: {x.Origin} | Fonte: {x.SourceStore}\n" +
            $"Componente: {x.Component} | Instância: {x.InstanceId ?? "Global"} | Duração: {dur} | Correlação: {x.CorrelationId}\n" +
            $"Versões: {x.PreviousVersion ?? "—"} -> {x.NewVersion ?? "—"} | Resultado: {x.Outcome}\n" +
            (string.IsNullOrWhiteSpace(x.FailureReason) ? "" : $"Motivo de falha: {x.FailureReason}\n") +
            $"Detalhes: {x.Details}";
    }

    public void Dispose() => disposed = true;
}
