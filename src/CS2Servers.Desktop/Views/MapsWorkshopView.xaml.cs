using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.Services;
using CS2Servers.Desktop.ViewModels;

namespace CS2Servers.Desktop.Views;

public partial class MapsWorkshopView : UserControl, IModuleView
{
    private readonly PanelViewModel panel;
    private readonly Func<Installation?> resolveInstallation;
    private readonly MapRotationStore rotationStore;
    private readonly RconService? rconService;
    private readonly SteamWorkshopService workshopService;
    private readonly MapArtworkService artworkService;
    private readonly MapCatalogService catalogService = new();
    private readonly Func<string, string, Task> onSetInitialMap;
    private readonly Func<IReadOnlySet<string>> getActiveInstanceMaps;
    private readonly Action<InstanceMapRotation>? onRotationUpdated;
    private readonly Action? onWorkshopLibraryUpdated;

    private IReadOnlyList<Cs2MapEntry> allMaps = [];
    private Dictionary<string, WorkshopItemMetadata> workshopLibrary = new(StringComparer.Ordinal);
    private readonly ObservableCollection<string> rotationMaps = [];
    private readonly CancellationTokenSource lifetimeCts = new();
    private CancellationTokenSource? activeWorkshopCts;
    private string configuredInitialMap = "de_mirage";
    private bool updatingSwitcher;
    private bool disposed;

    public sealed class MapCardItem(Cs2MapEntry entry, ImageSource? initialArtwork) : ObservableObject
    {
        public Cs2MapEntry Entry { get; } = entry;
        private ImageSource? thumbnail = initialArtwork;
        public ImageSource? Thumbnail
        {
            get => thumbnail;
            set => Set(ref thumbnail, value);
        }
    }

    public sealed class WorkshopCardItem(WorkshopItemMetadata metadata, bool isDownloaded, ImageSource? initialArtwork) : ObservableObject
    {
        public WorkshopItemMetadata Metadata { get; } = metadata;
        public string KindLabel => Metadata.IsCollection ? $"Coleção ({Metadata.ChildrenIds.Count} itens)" : "Mapa";
        public string AvailabilityLabel => isDownloaded ? "Instalado" : "Por transferir";
        private ImageSource? thumbnail = initialArtwork;
        public ImageSource? Thumbnail
        {
            get => thumbnail;
            set => Set(ref thumbnail, value);
        }
    }

    public MapsWorkshopView(
        PanelViewModel panel,
        Func<Installation?> resolveInstallation,
        MapRotationStore rotationStore,
        RconService? rconService,
        SteamWorkshopService workshopService,
        MapArtworkService artworkService,
        Func<string, string, Task> onSetInitialMap,
        Func<IReadOnlySet<string>> getActiveInstanceMaps,
        Action<InstanceMapRotation>? onRotationUpdated = null,
        Action? onWorkshopLibraryUpdated = null)
    {
        InitializeComponent();
        this.panel = panel;
        this.resolveInstallation = resolveInstallation;
        this.rotationStore = rotationStore;
        this.rconService = rconService;
        this.workshopService = workshopService;
        this.artworkService = artworkService;
        this.onSetInitialMap = onSetInitialMap;
        this.getActiveInstanceMaps = getActiveInstanceMaps;
        this.onRotationUpdated = onRotationUpdated;
        this.onWorkshopLibraryUpdated = onWorkshopLibraryUpdated;

        RotationMapsList.ItemsSource = rotationMaps;
    }

    public bool HasActiveOperation => activeWorkshopCts is not null;
    public string ActiveOperationDescription => "Transferência Steam Workshop em curso";
    public event Action? ActiveOperationCompleted;

    public void SaveUiState(ModuleUiStateCache cache)
    {
        cache.Save(NavSection.MapsWorkshop, new ModuleUiState(
            SelectedTabIndex: MapsTabs.SelectedIndex,
            SearchQuery: MapSearchBox.Text,
            FilterIndex: OriginFilterBox.SelectedIndex,
            SortIndex: MapSortBox.SelectedIndex,
            SelectedInstanceId: CurrentInstance?.Data.Id));
    }

    public void RestoreUiState(ModuleUiStateCache cache)
    {
        var st = cache.TryGet(NavSection.MapsWorkshop);
        if (st is null) return;
        MapsTabs.SelectedIndex = Math.Clamp(st.SelectedTabIndex, 0, Math.Max(0, MapsTabs.Items.Count - 1));
        MapSearchBox.Text = st.SearchQuery;
        if (st.FilterIndex >= 0 && st.FilterIndex < OriginFilterBox.Items.Count)
            OriginFilterBox.SelectedIndex = st.FilterIndex;
        if (st.SortIndex >= 0 && st.SortIndex < MapSortBox.Items.Count)
            MapSortBox.SelectedIndex = st.SortIndex;
        if (!string.IsNullOrEmpty(st.SelectedInstanceId))
        {
            var match = panel.AllInstances.FirstOrDefault(i => i.Data.Id == st.SelectedInstanceId);
            if (match is not null)
            {
                updatingSwitcher = true;
                SyncInstanceSwitcher();
                InstanceSwitcher.SelectedItem = match;
                updatingSwitcher = false;
            }
        }
    }

    public void OnNavigatedTo()
    {
        if (disposed) return;
        SyncInstanceSwitcher();
        _ = RefreshAllAsync();
    }

    public void OnNavigatedFrom()
    {
        // Mantém transferências Workshop ativas em segundo plano ao trocar de secção.
    }

    public void ApplyResponsiveLayout(double centralWidth, double centralHeight)
    {
        MapsRootGrid.Height = Math.Max(560, centralHeight);
    }

    public void CancelActiveOperation()
    {
        activeWorkshopCts?.Cancel();
    }

    private InstanceViewModel? CurrentInstance =>
        (InstanceSwitcher.SelectedItem as InstanceViewModel)
        ?? panel.Selected
        ?? panel.AllInstances.FirstOrDefault();

    private void SyncInstanceSwitcher()
    {
        updatingSwitcher = true;
        try
        {
            InstanceSwitcher.ItemsSource = panel.AllInstances;
            var target = panel.Selected ?? panel.AllInstances.FirstOrDefault();
            InstanceSwitcher.SelectedItem = target;
            configuredInitialMap = target?.Data.Map ?? "de_mirage";
        }
        finally
        {
            updatingSwitcher = false;
        }
    }

    private async void OnInstanceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingSwitcher || disposed) return;
        if (InstanceSwitcher.SelectedItem is InstanceViewModel vm)
        {
            panel.Selected = vm;
            configuredInitialMap = vm.Data.Map;
            UpdateInstanceHeaderAndMode();
            await LoadRotationAsync();
            await RefreshCurrentServerMapAsync();
        }
    }

    private void UpdateInstanceHeaderAndMode()
    {
        var current = CurrentInstance;
        if (current is null)
        {
            HeaderInstanceText.Text = "Catálogo de mapas · Sem instâncias configuradas";
            MapsModeBanner.Visibility = Visibility.Visible;
            MapsModeBannerText.Text = "Sem instância disponível. Crie ou carregue uma instância no Perfil V2 para configurar mapa inicial, RCON e rotações.";
            return;
        }

        HeaderInstanceText.Text = $"Mapas e Workshop · {current.Data.Name} ({current.Data.Id})";
        if (!current.IsProfileMode)
        {
            MapsModeBanner.Visibility = Visibility.Visible;
            MapsModeBannerText.Text = "Modo só de leitura / demonstração ativo: é possível consultar o catálogo local, mas alterações persistentes e RCON requerem o Perfil V2.";
        }
        else
        {
            MapsModeBanner.Visibility = Visibility.Collapsed;
        }
    }

    public async Task RefreshAllAsync()
    {
        if (disposed || lifetimeCts.IsCancellationRequested) return;
        UpdateInstanceHeaderAndMode();

        var installation = resolveInstallation();
        workshopLibrary = installation is not null
            ? await workshopService.LoadLibraryAsync(installation.Root, lifetimeCts.Token)
            : new Dictionary<string, WorkshopItemMetadata>(StringComparer.Ordinal);
        if (disposed || lifetimeCts.IsCancellationRequested) return;

        var downloads = workshopService.GetActiveDownloadsSnapshot();
        allMaps = await Task.Run(() => catalogService.ScanMaps(installation, workshopLibrary, downloads), lifetimeCts.Token);
        if (disposed || lifetimeCts.IsCancellationRequested) return;

        ApplyMapFilter();
        RefreshWorkshopLibraryCards();
        await LoadRotationAsync();
        if (disposed || lifetimeCts.IsCancellationRequested) return;
        await RefreshCurrentServerMapAsync();
    }

    private async Task<string?> RefreshCurrentServerMapAsync()
    {
        var current = CurrentInstance;
        if (current is null)
        {
            CurrentMapStatusText.Text = "Mapa atual no servidor: Nenhuma instância selecionada";
            return null;
        }
        if (rconService is null || !current.IsRconAvailable)
        {
            CurrentMapStatusText.Text = $"Mapa atual no servidor: Desconhecido (instância inativa · inicial: {current.Data.Map})";
            return null;
        }

        try
        {
            string? confirmed = null;
            try
            {
                var jsonLines = await rconService.SendCommandAsync(current.Data.Id, current.Data.Port, "status_json", lifetimeCts.Token);
                confirmed = MapCatalogService.TryParseConfirmedMapFromStatus(jsonLines);
            }
            catch { }

            if (confirmed is null)
            {
                var lines = await rconService.SendCommandAsync(current.Data.Id, current.Data.Port, "status", lifetimeCts.Token);
                confirmed = MapCatalogService.TryParseConfirmedMapFromStatus(lines);
            }

            CurrentMapStatusText.Text = confirmed is not null
                ? $"Mapa atual confirmado no servidor: {confirmed}"
                : "Mapa atual no servidor: Desconhecido (sem confirmação na resposta status)";
            return confirmed;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            CurrentMapStatusText.Text = "Mapa atual no servidor: Desconhecido (consulta RCON indisponível)";
            return null;
        }
    }

    private void ApplyMapFilter()
    {
        if (OriginFilterBox is null || MapSearchBox is null || InstalledMapsList is null) return;
        MapOrigin? origin = OriginFilterBox.SelectedIndex switch
        {
            1 => MapOrigin.Official,
            2 => MapOrigin.Custom,
            3 => MapOrigin.Workshop,
            _ => null
        };

        IEnumerable<Cs2MapEntry> filtered = MapCatalogService.FilterMaps(allMaps, MapSearchBox.Text, origin);
        int sortIdx = MapSortBox?.SelectedIndex ?? 0;
        filtered = sortIdx switch
        {
            1 => filtered.OrderBy(m => m.Origin).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase),
            2 => filtered.OrderByDescending(m => m.SizeBytes).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase),
            _ => filtered.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
        };

        var list = filtered.ToArray();
        MapCountText.Text = $"{list.Length} de {allMaps.Count} mapa(s)";
        var cards = list.Select(m => new MapCardItem(m, artworkService.GetVectorFallback(m.Id))).ToArray();
        InstalledMapsList.ItemsSource = cards;

        foreach (var card in cards)
        {
            if (card.Entry.Origin == MapOrigin.Workshop || !string.IsNullOrWhiteSpace(card.Entry.ThumbnailUrl))
                _ = LoadArtworkForMapCardAsync(card);
        }
    }

    private async Task LoadArtworkForMapCardAsync(MapCardItem card)
    {
        IReadOnlyList<string> addonIds = string.IsNullOrWhiteSpace(card.Entry.WorkshopId) ? [] : [card.Entry.WorkshopId];
        var art = await artworkService.GetArtworkAsync(card.Entry.Id, card.Entry.Id, addonIds, workshopLibrary, lifetimeCts.Token);
        if (!disposed && !lifetimeCts.IsCancellationRequested)
            card.Thumbnail = art;
    }

    private void RefreshWorkshopLibraryCards()
    {
        var installation = resolveInstallation();
        var cards = workshopLibrary.Values
            .OrderByDescending(m => m.IsCollection)
            .ThenBy(m => m.Title, StringComparer.OrdinalIgnoreCase)
            .Select(m => new WorkshopCardItem(
                m,
                MapCatalogService.IsWorkshopItemInstalled(installation, m.WorkshopId),
                artworkService.GetVectorFallback(m.Title)))
            .ToArray();

        WorkshopItemsList.ItemsSource = cards;
        foreach (var card in cards)
        {
            if (!string.IsNullOrWhiteSpace(card.Metadata.ThumbnailUrl))
                _ = LoadArtworkForWorkshopCardAsync(card);
        }
    }

    private async Task LoadArtworkForWorkshopCardAsync(WorkshopCardItem card)
    {
        var art = await artworkService.GetArtworkAsync(
            null,
            $"workshop:{card.Metadata.WorkshopId}",
            [card.Metadata.WorkshopId],
            workshopLibrary,
            lifetimeCts.Token);
        if (!disposed && !lifetimeCts.IsCancellationRequested)
            card.Thumbnail = art;
    }

    private async Task LoadRotationAsync()
    {
        var current = CurrentInstance;
        rotationMaps.Clear();
        if (current is null)
        {
            RotationStatusText.Text = "Selecione uma instância para gerir a rotação.";
            return;
        }

        var rot = await rotationStore.GetRotationAsync(current.Data.Id, current.Data.Map);
        foreach (string map in rot.Maps)
            rotationMaps.Add(map);

        var selectable = allMaps
            .Where(m => m.Availability == MapAvailability.Available)
            .Select(m => m.Id)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (!selectable.Contains(rot.InitialMap, StringComparer.OrdinalIgnoreCase))
            selectable.Insert(0, rot.InitialMap);

        InitialMapCombo.ItemsSource = selectable;
        InitialMapCombo.SelectedItem = rot.InitialMap;
        AvailableMapToAddCombo.ItemsSource = selectable;
        if (selectable.Count > 0 && AvailableMapToAddCombo.SelectedIndex < 0)
            AvailableMapToAddCombo.SelectedIndex = 0;

        CollectionIdBox.Text = rot.WorkshopCollectionId ?? "";
        AutoAdvanceCheck.IsChecked = rot.AutoAdvance;
        RotationStatusText.Text = $"{rotationMaps.Count} mapa(s) na rotação de '{current.Data.Name}'.";
    }

    private Window? OwnerWindow => Window.GetWindow(this);

    private async void RefreshAllClick(object sender, RoutedEventArgs e) => await RefreshAllAsync();

    private void OnMapFilterChanged(object sender, EventArgs e)
    {
        if (IsLoaded) ApplyMapFilter();
    }

    private async void SwitchMapRconClick(object sender, RoutedEventArgs e)
    {
        var current = CurrentInstance;
        if (current is null || sender is not Button { Tag: MapCardItem card } || rconService is null) return;
        if (!current.IsProfileMode || !current.IsRconAvailable)
        {
            MessageBox.Show(OwnerWindow, "A instância precisa de estar em execução no Perfil V2 para alterar o mapa via RCON.", "RCON indisponível", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            string cmd = card.Entry.Origin == MapOrigin.Workshop && card.Entry.WorkshopId is not null
                ? $"host_workshop_map {card.Entry.WorkshopId}"
                : RconCommandBuilder.BuildChangeLevel(card.Entry.Id);

            if (MessageBox.Show(OwnerWindow, $"Alterar o mapa em '{current.Data.Name}' para '{card.Entry.Name}' ({cmd})?", "Mudar mapa", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            var respLines = await rconService.SendCommandAsync(current.Data.Id, current.Data.Port, cmd);
            string respText = string.Join('\n', respLines);
            if (respText.Contains("invalid map name", StringComparison.OrdinalIgnoreCase) ||
                respText.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                respText.Contains("unknown command", StringComparison.OrdinalIgnoreCase))
            {
                CurrentMapStatusText.Text = $"Falha ao mudar mapa para '{card.Entry.Id}': {respText.Trim()}";
                MessageBox.Show(OwnerWindow, $"O servidor recusou a mudança de mapa:\n{respText.Trim()}", "Alterar mapa", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            CurrentMapStatusText.Text = $"A mudar para '{card.Entry.Id}'…";
            for (int attempt = 0; attempt < 16; attempt++)
            {
                if (disposed || lifetimeCts.IsCancellationRequested) break;
                await Task.Delay(500, lifetimeCts.Token);
                string? confirmed = await RefreshCurrentServerMapAsync();
                if (confirmed is not null && string.Equals(confirmed, card.Entry.Id, StringComparison.OrdinalIgnoreCase))
                    break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(OwnerWindow, ex.Message, "Alterar mapa", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void SetInitialMapClick(object sender, RoutedEventArgs e)
    {
        var current = CurrentInstance;
        if (current is null || !current.IsProfileMode || sender is not Button { Tag: MapCardItem card })
        {
            MessageBox.Show(OwnerWindow, "Selecione uma instância editável no Perfil V2.", "Mapa inicial", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string targetMap = card.Entry.Id;
        if (!MapCatalogService.IsValidMapOrWorkshopReference(targetMap))
        {
            MessageBox.Show(OwnerWindow, "Identificador de mapa inválido para arranque inicial.", "Mapa inicial", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            await onSetInitialMap(current.Data.Id, targetMap);
            configuredInitialMap = targetMap;
            await LoadRotationAsync();
            MessageBox.Show(OwnerWindow, $"Mapa inicial de '{current.Data.Name}' atualizado para '{targetMap}'.", "Mapa inicial", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(OwnerWindow, ex.Message, "Mapa inicial", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void AddToRotationClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MapCardItem card }) return;
        if (!rotationMaps.Contains(card.Entry.Id, StringComparer.OrdinalIgnoreCase))
            rotationMaps.Add(card.Entry.Id);
        MapsTabs.SelectedIndex = 2;
        RotationStatusText.Text = $"Adicionado '{card.Entry.Id}' (pendente de guardar).";
    }

    private void OpenMapLocationClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MapCardItem card } || string.IsNullOrWhiteSpace(card.Entry.FullPath))
        {
            MessageBox.Show(OwnerWindow, "Este mapa ainda não tem ficheiro local descarregado.", "Localização", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string? dir = Directory.Exists(card.Entry.FullPath) ? card.Entry.FullPath : Path.GetDirectoryName(card.Entry.FullPath);
        if (dir is not null && Directory.Exists(dir))
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
    }

    private async void RemoveCustomMapClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MapCardItem card }) return;
        var installation = resolveInstallation();
        if (installation is null) return;

        var allRotations = await rotationStore.GetAllRotationsAsync();
        var rotRefs = MapCatalogService.FindRotationReferences(card.Entry, allRotations);
        string rotWarning = rotRefs.Count > 0
            ? $"\n\nAviso: este mapa está referenciado na(s) rotação(ões) de: {string.Join(", ", rotRefs)}."
            : "";

        if (MessageBox.Show(OwnerWindow, $"Remover o mapa '{card.Entry.Name}' ({card.Entry.OriginLabel}) da base V2?{rotWarning}\nEsta ação apaga o ficheiro local e não pode ser desfeita.", "Confirmar remoção", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        try
        {
            MapCatalogService.RemoveCustomOrWorkshopMap(installation, card.Entry, getActiveInstanceMaps());
            await RefreshAllAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            MessageBox.Show(OwnerWindow, ex.Message, "Não foi possível remover", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void FetchWorkshopClick(object sender, RoutedEventArgs e)
    {
        try
        {
            WorkshopFetchBtn.IsEnabled = false;
            WorkshopStatusText.Text = "A consultar metadados no Steam Workshop…";
            var items = await workshopService.FetchMetadataAsync(WorkshopInputBox.Text);
            var installation = resolveInstallation();
            if (installation is not null)
                await workshopService.SaveLibraryItemsAsync(installation.Root, items);

            var primary = items[0];
            if (primary.IsCollection)
            {
                CollectionIdBox.Text = primary.WorkshopId;
                WorkshopStatusText.Text = $"Coleção '{primary.Title}' encontrada ({primary.ChildrenIds.Count} item(ns)).";
            }
            else
            {
                WorkshopStatusText.Text = $"Mapa '{primary.Title}' (ID {primary.WorkshopId}, autor {primary.Author}) consultado.";
            }

            onWorkshopLibraryUpdated?.Invoke();
            await RefreshAllAsync();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or System.Net.Http.HttpRequestException)
        {
            WorkshopStatusText.Text = ex.Message;
        }
        finally
        {
            if (!disposed) WorkshopFetchBtn.IsEnabled = true;
        }
    }

    private async void DownloadWorkshopClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string id = SteamWorkshopService.ParseWorkshopInput(WorkshopInputBox.Text);
            if (!workshopLibrary.TryGetValue(id, out var existing))
            {
                WorkshopStatusText.Text = "A verificar metadados antes de transferir…";
                var fetched = await workshopService.FetchMetadataAsync(id);
                var installation = resolveInstallation();
                if (installation is not null)
                    await workshopService.SaveLibraryItemsAsync(installation.Root, fetched);
                existing = fetched.FirstOrDefault();
            }

            string[] ids = existing is { IsCollection: true, ChildrenIds.Count: > 0 }
                ? existing.ChildrenIds.Distinct(StringComparer.Ordinal).ToArray()
                : [id];
            await DownloadItemsAsync(ids);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or System.Net.Http.HttpRequestException)
        {
            WorkshopStatusText.Text = ex.Message;
        }
    }

    private async void DownloadWorkshopCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: WorkshopCardItem card }) return;
        string[] ids = card.Metadata.IsCollection && card.Metadata.ChildrenIds.Count > 0
            ? card.Metadata.ChildrenIds.ToArray()
            : [card.Metadata.WorkshopId];
        await DownloadItemsAsync(ids);
    }

    private async Task DownloadItemsAsync(IReadOnlyList<string> ids)
    {
        if (activeWorkshopCts is not null) return;
        var installation = resolveInstallation();
        if (installation is null)
        {
            WorkshopStatusText.Text = "Configure a base V2 em 'Base CS2' antes de transferir itens Workshop.";
            return;
        }

        activeWorkshopCts = new CancellationTokenSource();
        WorkshopFetchBtn.IsEnabled = WorkshopDownloadBtn.IsEnabled = false;
        WorkshopCancelBtn.IsEnabled = true;
        WorkshopProgressBar.IsIndeterminate = true;

        try
        {
            foreach (string id in ids)
            {
                if (activeWorkshopCts.IsCancellationRequested) break;
                var progress = new Progress<WorkshopOperationProgress>(p =>
                {
                    if (!disposed) Dispatcher.InvokeAsync(() => WorkshopStatusText.Text = p.Message);
                });
                var result = await Task.Run(() => workshopService.DownloadOrUpdateAsync(installation, id, progress, activeWorkshopCts.Token));
                if (!disposed) WorkshopStatusText.Text = result.Message;
                if (result.State is WorkshopOperationState.Cancelled or WorkshopOperationState.Failed)
                    break;
            }
            onWorkshopLibraryUpdated?.Invoke();
            await RefreshAllAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            if (!disposed) WorkshopStatusText.Text = ex.Message;
        }
        finally
        {
            activeWorkshopCts?.Dispose();
            activeWorkshopCts = null;
            if (!disposed)
            {
                WorkshopProgressBar.IsIndeterminate = false;
                WorkshopProgressBar.Value = 0;
                WorkshopFetchBtn.IsEnabled = WorkshopDownloadBtn.IsEnabled = true;
                WorkshopCancelBtn.IsEnabled = false;
            }
            ActiveOperationCompleted?.Invoke();
        }
    }

    private void CancelWorkshopClick(object sender, RoutedEventArgs e) => activeWorkshopCts?.Cancel();

    private void OpenWorkshopPageClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string id = SteamWorkshopService.ParseWorkshopInput(WorkshopInputBox.Text);
            OpenExternalUri(SteamWorkshopService.BuildWorkshopPageUri(id));
        }
        catch (ArgumentException ex)
        {
            WorkshopStatusText.Text = ex.Message;
        }
    }

    private void OpenWorkshopCardPageClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: WorkshopCardItem card }) return;
        OpenExternalUri(SteamWorkshopService.BuildWorkshopPageUri(card.Metadata.WorkshopId));
    }

    private void AddWorkshopToRotationClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: WorkshopCardItem card }) return;
        if (card.Metadata.IsCollection)
        {
            CollectionIdBox.Text = card.Metadata.WorkshopId;
            MapsTabs.SelectedIndex = 2;
            RotationStatusText.Text = $"Coleção {card.Metadata.WorkshopId} selecionada na rotação (pendente de guardar).";
        }
        else
        {
            string id = $"workshop:{card.Metadata.WorkshopId}";
            if (!rotationMaps.Contains(id, StringComparer.OrdinalIgnoreCase))
                rotationMaps.Add(id);
            MapsTabs.SelectedIndex = 2;
            RotationStatusText.Text = $"Adicionado '{id}' à rotação (pendente de guardar).";
        }
    }

    private static void OpenExternalUri(Uri uri) =>
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });

    private void AddSelectedAvailableToRotationClick(object sender, RoutedEventArgs e)
    {
        if (AvailableMapToAddCombo.SelectedItem is string mapId &&
            !rotationMaps.Contains(mapId, StringComparer.OrdinalIgnoreCase))
        {
            rotationMaps.Add(mapId);
            RotationStatusText.Text = $"Adicionado '{mapId}' (pendente de guardar).";
        }
    }

    private void MoveRotationUpClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string mapId }) return;
        int idx = rotationMaps.IndexOf(mapId);
        if (idx > 0) rotationMaps.Move(idx, idx - 1);
    }

    private void MoveRotationDownClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string mapId }) return;
        int idx = rotationMaps.IndexOf(mapId);
        if (idx >= 0 && idx < rotationMaps.Count - 1) rotationMaps.Move(idx, idx + 1);
    }

    private void RemoveFromRotationClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string mapId }) return;
        rotationMaps.Remove(mapId);
    }

    private async Task<InstanceMapRotation> SaveRotationCoreAsync(InstanceViewModel current)
    {
        string initial = InitialMapCombo.SelectedItem as string ?? current.Data.Map;
        var availableIds = allMaps
            .Where(m => m.Availability == MapAvailability.Available)
            .Select(m => m.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        IReadOnlyCollection<string>? validationSet = availableIds.Count > 0 ? availableIds : null;
        var rot = new InstanceMapRotation(
            current.Data.Id,
            initial,
            rotationMaps.ToArray(),
            CollectionIdBox.Text,
            AutoAdvanceCheck.IsChecked == true);

        return await rotationStore.SaveRotationAsync(rot, validationSet);
    }

    private async void SaveRotationClick(object sender, RoutedEventArgs e)
    {
        var current = CurrentInstance;
        if (current is null || !current.IsProfileMode)
        {
            MessageBox.Show(OwnerWindow, "Selecione uma instância editável no Perfil V2.", "Rotação", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            var saved = await SaveRotationCoreAsync(current);
            if (!string.Equals(saved.InitialMap, current.Data.Map, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(saved.InitialMap, configuredInitialMap, StringComparison.OrdinalIgnoreCase))
            {
                await onSetInitialMap(current.Data.Id, saved.InitialMap);
                configuredInitialMap = saved.InitialMap;
            }
            onRotationUpdated?.Invoke(saved);
            RotationStatusText.Text = $"Rotação guardada ({saved.Maps.Count} mapa(s); inicial: {saved.InitialMap}).";
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IOException or InvalidOperationException)
        {
            RotationStatusText.Text = ex.Message;
            MessageBox.Show(OwnerWindow, ex.Message, "Rotação inválida", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void ApplyRotationNowClick(object sender, RoutedEventArgs e)
    {
        var current = CurrentInstance;
        if (current is null || !current.IsProfileMode)
        {
            MessageBox.Show(OwnerWindow, "Selecione uma instância editável no Perfil V2.", "Rotação", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            var saved = await SaveRotationCoreAsync(current);
            if (!string.Equals(saved.InitialMap, current.Data.Map, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(saved.InitialMap, configuredInitialMap, StringComparison.OrdinalIgnoreCase))
            {
                await onSetInitialMap(current.Data.Id, saved.InitialMap);
                configuredInitialMap = saved.InitialMap;
            }
            onRotationUpdated?.Invoke(saved);

            if (rconService is null || !current.IsRconAvailable)
            {
                RotationStatusText.Text = "Rotação guardada para o próximo arranque (instância atualmente parada).";
                return;
            }

            foreach (string line in MapRotationStore.BuildRotationCfgLines(saved))
            {
                if (line.StartsWith("//", StringComparison.Ordinal)) continue;
                if (onRotationUpdated is not null && line.StartsWith("nextlevel ", StringComparison.OrdinalIgnoreCase)) continue;
                await rconService.SendCommandAsync(current.Data.Id, current.Data.Port, line);
            }

            if (!string.IsNullOrWhiteSpace(saved.WorkshopCollectionId))
                await rconService.SendCommandAsync(current.Data.Id, current.Data.Port, $"host_workshop_collection {saved.WorkshopCollectionId}");

            RotationStatusText.Text = "Rotação guardada e diretivas aplicadas ao servidor via RCON.";
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            RotationStatusText.Text = ex.Message;
            MessageBox.Show(OwnerWindow, ex.Message, "Aplicar rotação", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        activeWorkshopCts?.Cancel();
        activeWorkshopCts?.Dispose();
        activeWorkshopCts = null;
        lifetimeCts.Cancel();
        lifetimeCts.Dispose();
        InstalledMapsList.ItemsSource = null;
        WorkshopItemsList.ItemsSource = null;
        RotationMapsList.ItemsSource = null;
        allMaps = [];
        workshopLibrary.Clear();
        rotationMaps.Clear();
        ActiveOperationCompleted = null;
    }
}
