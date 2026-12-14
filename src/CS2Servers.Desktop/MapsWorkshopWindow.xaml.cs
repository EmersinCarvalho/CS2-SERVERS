using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.ViewModels;

namespace CS2Servers.Desktop;

public partial class MapsWorkshopWindow : Window
{
    private const int MaxThumbnailCache = 50;
    private static readonly HttpClient ThumbnailHttp = new() { Timeout = TimeSpan.FromSeconds(12) };
    private static readonly Dictionary<string, BitmapImage> ThumbnailCache = new(StringComparer.Ordinal);
    private static readonly Queue<string> ThumbnailOrder = new();
    private static readonly object ThumbnailLock = new();

    private readonly InstanceViewModel instance;
    private readonly Func<Installation?> resolveInstallation;
    private readonly MapCatalogService catalogService = new();
    private readonly SteamWorkshopService workshopService = new(ThumbnailHttp);
    private readonly MapRotationStore rotationStore;
    private readonly RconService? rconService;
    private readonly Func<string, Task> onSetInitialMap;
    private readonly Func<IReadOnlySet<string>> getActiveInstanceMaps;
    private readonly Action<InstanceMapRotation>? onRotationUpdated;
    private readonly Func<InstanceViewModel?> resolveLiveInstance;
    private string configuredInitialMap;

    private IReadOnlyList<Cs2MapEntry> allMaps = [];
    private Dictionary<string, WorkshopItemMetadata> workshopLibrary = new(StringComparer.Ordinal);
    private readonly ObservableCollection<string> rotationMaps = [];
    private CancellationTokenSource? activeWorkshopCts;

    public sealed class MapCardItem(Cs2MapEntry entry) : ObservableObject
    {
        public Cs2MapEntry Entry { get; } = entry;
        private BitmapImage? thumbnail;
        public BitmapImage? Thumbnail
        {
            get => thumbnail;
            set => Set(ref thumbnail, value);
        }
    }

    public sealed class WorkshopCardItem(WorkshopItemMetadata metadata, bool isDownloaded) : ObservableObject
    {
        public WorkshopItemMetadata Metadata { get; } = metadata;
        public string KindLabel => Metadata.IsCollection ? $"Coleção ({Metadata.ChildrenIds.Count} itens)" : "Mapa";
        public string AvailabilityLabel => isDownloaded ? "Instalado" : "Por transferir";
        private BitmapImage? thumbnail;
        public BitmapImage? Thumbnail
        {
            get => thumbnail;
            set => Set(ref thumbnail, value);
        }
    }

    public MapsWorkshopWindow(
        InstanceViewModel instance,
        Func<Installation?> resolveInstallation,
        MapRotationStore rotationStore,
        RconService? rconService,
        Func<string, Task> onSetInitialMap,
        Func<IReadOnlySet<string>> getActiveInstanceMaps,
        Action<InstanceMapRotation>? onRotationUpdated = null,
        Func<InstanceViewModel?>? resolveLiveInstance = null)
    {
        InitializeComponent();
        this.instance = instance;
        this.resolveInstallation = resolveInstallation;
        this.rotationStore = rotationStore;
        this.rconService = rconService;
        this.onSetInitialMap = onSetInitialMap;
        this.getActiveInstanceMaps = getActiveInstanceMaps;
        this.onRotationUpdated = onRotationUpdated;
        this.resolveLiveInstance = resolveLiveInstance ?? (() => this.instance);
        this.configuredInitialMap = instance.Data.Map;

        HeaderInstanceText.Text = $"Mapas e Workshop · {instance.Data.Name} ({instance.Data.Id})";
        RotationMapsList.ItemsSource = rotationMaps;
        Loaded += async (_, _) => await RefreshAllAsync();
        Closing += (_, args) =>
        {
            if (activeWorkshopCts is not null)
            {
                activeWorkshopCts.Cancel();
                args.Cancel = true;
                WorkshopStatusText.Text = "A cancelar transferência Workshop. Aguarde…";
            }
        };
        Closed += (_, _) =>
        {
            InstalledMapsList.ItemsSource = null;
            WorkshopItemsList.ItemsSource = null;
            RotationMapsList.ItemsSource = null;
            allMaps = [];
            workshopLibrary.Clear();
            rotationMaps.Clear();
        };
    }

    private async Task RefreshAllAsync()
    {
        var installation = resolveInstallation();
        if (installation is not null)
            workshopLibrary = await workshopService.LoadLibraryAsync(installation.Root);
        else
            workshopLibrary = new(StringComparer.Ordinal);

        var downloads = workshopService.GetActiveDownloadsSnapshot();
        allMaps = await Task.Run(() => catalogService.ScanMaps(installation, workshopLibrary, downloads));

        ApplyMapFilter();
        RefreshWorkshopLibraryCards();
        await LoadRotationAsync();
        await RefreshCurrentServerMapAsync();
    }

    private InstanceViewModel LiveInstance => resolveLiveInstance() ?? instance;

    private async Task<string?> RefreshCurrentServerMapAsync()
    {
        var current = LiveInstance;
        if (rconService is null || !current.IsRconAvailable)
        {
            CurrentMapStatusText.Text = $"Mapa atual no servidor: Desconhecido (instância inativa · inicial configurado: {current.Data.Map})";
            return null;
        }
        try
        {
            string? confirmed = null;
            try
            {
                var jsonLines = await rconService.SendCommandAsync(current.Data.Id, current.Data.Port, "status_json");
                confirmed = MapCatalogService.TryParseConfirmedMapFromStatus(jsonLines);
            }
            catch { }

            if (confirmed is null)
            {
                var lines = await rconService.SendCommandAsync(current.Data.Id, current.Data.Port, "status");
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
        MapOrigin? origin = OriginFilterBox.SelectedIndex switch
        {
            1 => MapOrigin.Official,
            2 => MapOrigin.Custom,
            3 => MapOrigin.Workshop,
            _ => null
        };
        var filtered = MapCatalogService.FilterMaps(allMaps, MapSearchBox.Text, origin);
        var cards = filtered.Select(m => new MapCardItem(m)).ToArray();
        InstalledMapsList.ItemsSource = cards;
        foreach (var card in cards)
        {
            if (!string.IsNullOrWhiteSpace(card.Entry.ThumbnailUrl))
                _ = LoadThumbnailAsync(card.Entry.ThumbnailUrl, img => card.Thumbnail = img);
        }
    }

    private void RefreshWorkshopLibraryCards()
    {
        var installation = resolveInstallation();

        var cards = workshopLibrary.Values
            .OrderByDescending(m => m.IsCollection)
            .ThenBy(m => m.Title, StringComparer.OrdinalIgnoreCase)
            .Select(m => new WorkshopCardItem(m, MapCatalogService.IsWorkshopItemInstalled(installation, m.WorkshopId)))
            .ToArray();

        WorkshopItemsList.ItemsSource = cards;
        foreach (var card in cards)
        {
            if (!string.IsNullOrWhiteSpace(card.Metadata.ThumbnailUrl))
                _ = LoadThumbnailAsync(card.Metadata.ThumbnailUrl, img => card.Thumbnail = img);
        }
    }

    private async Task LoadRotationAsync()
    {
        var rot = await rotationStore.GetRotationAsync(instance.Data.Id, instance.Data.Map);
        rotationMaps.Clear();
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
        RotationStatusText.Text = $"{rotationMaps.Count} mapa(s) na rotação de '{instance.Data.Name}'.";
    }

    private async Task LoadThumbnailAsync(string url, Action<BitmapImage> apply)
    {
        lock (ThumbnailLock)
        {
            if (ThumbnailCache.TryGetValue(url, out var cached))
            {
                apply(cached);
                return;
            }
        }

        try
        {
            byte[] bytes = await ThumbnailHttp.GetByteArrayAsync(url);
            var img = await Task.Run(() =>
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 120;
                bmp.StreamSource = new MemoryStream(bytes);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            });

            lock (ThumbnailLock)
            {
                if (!ThumbnailCache.ContainsKey(url))
                {
                    if (ThumbnailOrder.Count >= MaxThumbnailCache)
                    {
                        string oldest = ThumbnailOrder.Dequeue();
                        ThumbnailCache.Remove(oldest);
                    }
                    ThumbnailOrder.Enqueue(url);
                    ThumbnailCache[url] = img;
                }
            }
            await Dispatcher.InvokeAsync(() => apply(img));
        }
        catch { }
    }

    private async void RefreshAllClick(object sender, RoutedEventArgs e) => await RefreshAllAsync();

    private void OnMapFilterChanged(object sender, EventArgs e)
    {
        if (IsLoaded) ApplyMapFilter();
    }

    private async void SwitchMapRconClick(object sender, RoutedEventArgs e)
    {
        var current = LiveInstance;
        if (sender is not Button { Tag: MapCardItem card } || rconService is null) return;
        if (!current.IsRconAvailable)
        {
            MessageBox.Show(this, "A instância precisa de estar em execução para alterar o mapa via RCON.", "RCON indisponível", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            string cmd = card.Entry.Origin == MapOrigin.Workshop && card.Entry.WorkshopId is not null
                ? $"host_workshop_map {card.Entry.WorkshopId}"
                : RconCommandBuilder.BuildChangeLevel(card.Entry.Id);

            if (MessageBox.Show(this, $"Alterar o mapa em '{current.Data.Name}' para '{card.Entry.Name}' ({cmd})?", "Mudar mapa", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            var respLines = await rconService.SendCommandAsync(current.Data.Id, current.Data.Port, cmd);
            string respText = string.Join('\n', respLines);
            if (respText.Contains("invalid map name", StringComparison.OrdinalIgnoreCase) ||
                respText.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                respText.Contains("unknown command", StringComparison.OrdinalIgnoreCase))
            {
                CurrentMapStatusText.Text = $"Falha ao mudar mapa para '{card.Entry.Id}': {respText.Trim()}";
                MessageBox.Show(this, $"O servidor recusou a mudança de mapa:\n{respText.Trim()}", "Alterar mapa", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            CurrentMapStatusText.Text = $"A mudar para '{card.Entry.Id}'…";
            for (int attempt = 0; attempt < 16; attempt++)
            {
                await Task.Delay(500);
                string? confirmed = await RefreshCurrentServerMapAsync();
                if (confirmed is not null && string.Equals(confirmed, card.Entry.Id, StringComparison.OrdinalIgnoreCase))
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(this, ex.Message, "Alterar mapa", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void SetInitialMapClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MapCardItem card }) return;
        string targetMap = card.Entry.Id;

        if (!MapCatalogService.IsValidMapOrWorkshopReference(targetMap))
        {
            MessageBox.Show(this, "Identificador de mapa inválido para arranque inicial.", "Mapa inicial", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            await onSetInitialMap(targetMap);
            configuredInitialMap = targetMap;
            await LoadRotationAsync();
            MessageBox.Show(this, $"Mapa inicial de '{LiveInstance.Data.Name}' atualizado para '{targetMap}'.", "Mapa inicial", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(this, ex.Message, "Mapa inicial", MessageBoxButton.OK, MessageBoxImage.Warning);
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
            MessageBox.Show(this, "Este mapa ainda não tem ficheiro local descarregado.", "Localização", MessageBoxButton.OK, MessageBoxImage.Information);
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

        if (MessageBox.Show(this, $"Remover o mapa '{card.Entry.Name}' ({card.Entry.OriginLabel}) da base V2?{rotWarning}\nEsta ação apaga o ficheiro local e não pode ser desfeita.", "Confirmar remoção", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        try
        {
            MapCatalogService.RemoveCustomOrWorkshopMap(installation, card.Entry, getActiveInstanceMaps());
            await RefreshAllAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, "Não foi possível remover", MessageBoxButton.OK, MessageBoxImage.Warning);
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

            await RefreshAllAsync();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or HttpRequestException)
        {
            WorkshopStatusText.Text = ex.Message;
        }
        finally
        {
            WorkshopFetchBtn.IsEnabled = true;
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
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or HttpRequestException)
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
        var installation = resolveInstallation();
        if (installation is null)
        {
            WorkshopStatusText.Text = "Configure a base V2 em 'Base CS2' antes de transferir itens Workshop.";
            return;
        }

        activeWorkshopCts = new CancellationTokenSource();
        WorkshopFetchBtn.IsEnabled = WorkshopDownloadBtn.IsEnabled = false;
        WorkshopCancelBtn.IsEnabled = true;

        try
        {
            foreach (string id in ids)
            {
                if (activeWorkshopCts.IsCancellationRequested) break;
                var progress = new Progress<WorkshopOperationProgress>(p =>
                    Dispatcher.InvokeAsync(() => WorkshopStatusText.Text = p.Message));
                var result = await Task.Run(() => workshopService.DownloadOrUpdateAsync(installation, id, progress, activeWorkshopCts.Token));
                WorkshopStatusText.Text = result.Message;
                if (result.State is WorkshopOperationState.Cancelled or WorkshopOperationState.Failed)
                    break;
            }
            await RefreshAllAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            WorkshopStatusText.Text = ex.Message;
        }
        finally
        {
            activeWorkshopCts?.Dispose();
            activeWorkshopCts = null;
            WorkshopFetchBtn.IsEnabled = WorkshopDownloadBtn.IsEnabled = true;
            WorkshopCancelBtn.IsEnabled = false;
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

    private static void OpenExternalUri(Uri uri)
    {
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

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

    private async Task<InstanceMapRotation> SaveRotationCoreAsync()
    {
        string initial = InitialMapCombo.SelectedItem as string ?? instance.Data.Map;
        var availableIds = allMaps
            .Where(m => m.Availability == MapAvailability.Available)
            .Select(m => m.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // If base maps are present on disk, enforce availability; otherwise validate format strictly.
        IReadOnlyCollection<string>? validationSet = availableIds.Count > 0 ? availableIds : null;
        var rot = new InstanceMapRotation(
            instance.Data.Id,
            initial,
            rotationMaps.ToArray(),
            CollectionIdBox.Text,
            AutoAdvanceCheck.IsChecked == true);

        return await rotationStore.SaveRotationAsync(rot, validationSet);
    }

    private async void SaveRotationClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var saved = await SaveRotationCoreAsync();
            if (!string.Equals(saved.InitialMap, LiveInstance.Data.Map, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(saved.InitialMap, configuredInitialMap, StringComparison.OrdinalIgnoreCase))
            {
                await onSetInitialMap(saved.InitialMap);
                configuredInitialMap = saved.InitialMap;
            }
            onRotationUpdated?.Invoke(saved);
            RotationStatusText.Text = $"Rotação guardada ({saved.Maps.Count} mapa(s); inicial: {saved.InitialMap}).";
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IOException or InvalidOperationException)
        {
            RotationStatusText.Text = ex.Message;
            MessageBox.Show(this, ex.Message, "Rotação inválida", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void ApplyRotationNowClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var saved = await SaveRotationCoreAsync();
            if (!string.Equals(saved.InitialMap, LiveInstance.Data.Map, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(saved.InitialMap, configuredInitialMap, StringComparison.OrdinalIgnoreCase))
            {
                await onSetInitialMap(saved.InitialMap);
                configuredInitialMap = saved.InitialMap;
            }
            onRotationUpdated?.Invoke(saved);

            var current = LiveInstance;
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
            MessageBox.Show(this, ex.Message, "Aplicar rotação", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
