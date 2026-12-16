using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CS2Servers.Core.Maps;

namespace CS2Servers.Desktop.Services;

/// <summary>
/// Fornece banners panorâmicos locais (100% vetoriais e redistribuíveis) para mapas oficiais CS2
/// e transferências assíncronas com cache limitada para miniaturas do Steam Workshop.
/// </summary>
public sealed class MapArtworkService : IDisposable
{
    public const int MaxCacheEntries = 24;
    public const int TargetDecodeWidth = 360;

    private readonly HttpClient http;
    private readonly bool ownsHttpClient;
    private readonly object cacheLock = new();
    private readonly Dictionary<string, ImageSource> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> cacheOrder = new();
    private readonly ConcurrentDictionary<string, Task<ImageSource?>> inFlightDownloads = new(StringComparer.Ordinal);
    private bool disposed;

    public MapArtworkService(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            http = httpClient;
            ownsHttpClient = false;
        }
        else
        {
            http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            ownsHttpClient = true;
        }
    }

    public int CachedCount
    {
        get
        {
            lock (cacheLock) return cache.Count;
        }
    }

    public static string ResolveMapKey(string? confirmedMap, string configuredMap)
    {
        string raw = !string.IsNullOrWhiteSpace(confirmedMap) ? confirmedMap.Trim() : (configuredMap ?? "").Trim();
        if (raw.Length == 0) return "unknown";

        int slash = raw.LastIndexOf('/');
        if (slash >= 0 && slash < raw.Length - 1)
            raw = raw[(slash + 1)..];
        int backslash = raw.LastIndexOf('\\');
        if (backslash >= 0 && backslash < raw.Length - 1)
            raw = raw[(backslash + 1)..];

        if (raw.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase))
            raw = raw[..^4];

        return raw.ToLowerInvariant();
    }

    public ImageSource GetVectorFallback(string? mapName)
    {
        string key = ResolveMapKey(null, mapName ?? "");
        string cacheKey = $"vec:{key}";

        lock (cacheLock)
        {
            if (cache.TryGetValue(cacheKey, out var existing))
                return existing;
        }

        var image = BuildPanoramicVectorBanner(key);
        PutCache(cacheKey, image);
        return image;
    }

    public async Task<ImageSource> GetArtworkAsync(
        string? confirmedMap,
        string configuredMap,
        IReadOnlyList<string> workshopAddonIds,
        IReadOnlyDictionary<string, WorkshopItemMetadata>? workshopLibrary,
        CancellationToken token = default)
    {
        string key = ResolveMapKey(confirmedMap, configuredMap);
        string? previewUrl = ResolveWorkshopPreviewUrl(key, workshopAddonIds, workshopLibrary);

        if (!string.IsNullOrWhiteSpace(previewUrl))
        {
            string urlKey = $"url:{previewUrl}";
            lock (cacheLock)
            {
                if (cache.TryGetValue(urlKey, out var cachedImg))
                    return cachedImg;
            }

            if (!token.IsCancellationRequested && !disposed)
            {
                var downloaded = await DownloadThumbnailAsync(previewUrl, token);
                if (downloaded is not null)
                    return downloaded;
            }
        }

        return GetVectorFallback(key);
    }

    private async Task<ImageSource?> DownloadThumbnailAsync(string url, CancellationToken token)
    {
        if (disposed || token.IsCancellationRequested) return null;

        string urlKey = $"url:{url}";
        var task = inFlightDownloads.GetOrAdd(urlKey, _ => FetchAndDecodeAsync(url, urlKey));
        try
        {
            return await task.WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<ImageSource?> FetchAndDecodeAsync(string url, string urlKey)
    {
        try
        {
            if (disposed) return null;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            byte[] bytes = await http.GetByteArrayAsync(url, cts.Token);
            if (bytes.Length == 0 || bytes.Length > 4 * 1024 * 1024)
                return null;

            var bmp = new BitmapImage();
            using (var ms = new MemoryStream(bytes))
            {
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = TargetDecodeWidth;
                bmp.StreamSource = ms;
                bmp.EndInit();
            }
            bmp.Freeze();

            PutCache(urlKey, bmp);
            return bmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            inFlightDownloads.TryRemove(urlKey, out _);
        }
    }

    private static string? ResolveWorkshopPreviewUrl(
        string mapKey,
        IReadOnlyList<string> workshopAddonIds,
        IReadOnlyDictionary<string, WorkshopItemMetadata>? workshopLibrary)
    {
        if (workshopLibrary is null || workshopLibrary.Count == 0) return null;

        if (SteamWorkshopService.IsValidWorkshopId(mapKey) && workshopLibrary.TryGetValue(mapKey, out var direct))
            return IsSafeHttpUrl(direct.ThumbnailUrl) ? direct.ThumbnailUrl : null;

        foreach (string wid in workshopAddonIds)
        {
            if (!workshopLibrary.TryGetValue(wid, out var meta)) continue;
            if (IsSafeHttpUrl(meta.ThumbnailUrl) &&
                (meta.Title.Contains(mapKey, StringComparison.OrdinalIgnoreCase) || workshopAddonIds.Count == 1))
            {
                return meta.ThumbnailUrl;
            }
        }

        return null;
    }

    private static bool IsSafeHttpUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    private void PutCache(string cacheKey, ImageSource image)
    {
        lock (cacheLock)
        {
            if (disposed) return;
            if (cache.ContainsKey(cacheKey))
            {
                cache[cacheKey] = image;
                return;
            }

            while (cache.Count >= MaxCacheEntries && cacheOrder.Count > 0)
            {
                string oldest = cacheOrder.Dequeue();
                cache.Remove(oldest);
            }

            cache[cacheKey] = image;
            cacheOrder.Enqueue(cacheKey);
        }
    }

    public void ClearCache()
    {
        lock (cacheLock)
        {
            cache.Clear();
            cacheOrder.Clear();
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ClearCache();
        inFlightDownloads.Clear();
        if (ownsHttpClient)
            http.Dispose();
    }

    private static (Color Top, Color Bottom, Color Accent, string SilhouetteData) ResolveMapVisualTheme(string mapKey) => mapKey switch
    {
        "de_mirage" => (
            Color.FromRgb(0x1D, 0x24, 0x33),
            Color.FromRgb(0x3B, 0x2A, 0x20),
            Color.FromRgb(0xF5, 0x9E, 0x0B),
            "M 0 112 L 48 112 L 48 76 L 82 76 L 82 62 L 106 62 L 106 94 L 154 94 L 154 52 L 190 36 L 226 52 L 226 92 L 280 92 L 280 68 L 340 68 L 340 84 L 440 84 L 440 140 L 0 140 Z"),
        "de_dust2" => (
            Color.FromRgb(0x17, 0x26, 0x34),
            Color.FromRgb(0x3D, 0x31, 0x1E),
            Color.FromRgb(0xFB, 0xBF, 0x24),
            "M 0 110 L 60 110 L 76 74 L 116 74 L 130 98 L 190 98 L 210 56 L 252 56 L 266 86 L 320 86 L 336 62 L 388 62 L 404 102 L 440 102 L 440 140 L 0 140 Z"),
        "de_inferno" => (
            Color.FromRgb(0x1E, 0x1D, 0x2C),
            Color.FromRgb(0x3A, 0x21, 0x22),
            Color.FromRgb(0xF8, 0x71, 0x71),
            "M 0 114 L 54 114 L 54 78 L 88 54 L 122 78 L 122 100 L 180 100 L 180 42 L 204 28 L 228 42 L 228 96 L 300 96 L 320 66 L 368 66 L 386 92 L 440 92 L 440 140 L 0 140 Z"),
        "de_nuke" => (
            Color.FromRgb(0x0E, 0x20, 0x33),
            Color.FromRgb(0x13, 0x2D, 0x42),
            Color.FromRgb(0x38, 0xBD, 0xF8),
            "M 0 112 L 42 112 L 42 64 L 124 64 L 124 96 L 166 96 L 182 40 L 238 40 L 254 96 L 306 96 L 306 58 L 372 58 L 372 104 L 440 104 L 440 140 L 0 140 Z"),
        "de_ancient" => (
            Color.FromRgb(0x11, 0x23, 0x20),
            Color.FromRgb(0x18, 0x34, 0x2B),
            Color.FromRgb(0x34, 0xD3, 0x99),
            "M 0 116 L 64 116 L 94 74 L 136 74 L 166 44 L 274 44 L 304 74 L 348 74 L 380 112 L 440 112 L 440 140 L 0 140 Z"),
        "de_anubis" => (
            Color.FromRgb(0x15, 0x22, 0x30),
            Color.FromRgb(0x2E, 0x2B, 0x21),
            Color.FromRgb(0x5E, 0xEA, 0xD4),
            "M 0 108 L 70 108 L 118 48 L 168 108 L 222 108 L 256 64 L 314 64 L 344 96 L 392 52 L 440 98 L 440 140 L 0 140 Z"),
        "de_vertigo" => (
            Color.FromRgb(0x14, 0x1D, 0x2B),
            Color.FromRgb(0x22, 0x2D, 0x3D),
            Color.FromRgb(0xFB, 0xBF, 0x24),
            "M 0 118 L 52 118 L 52 52 L 96 52 L 96 106 L 146 106 L 146 34 L 204 34 L 204 94 L 276 94 L 276 48 L 336 48 L 336 102 L 440 102 L 440 140 L 0 140 Z"),
        "de_overpass" => (
            Color.FromRgb(0x13, 0x20, 0x2D),
            Color.FromRgb(0x1A, 0x2E, 0x35),
            Color.FromRgb(0x5E, 0xEA, 0xD4),
            "M 0 88 L 440 88 L 440 102 L 352 102 L 340 124 L 296 124 L 284 102 L 156 102 L 144 124 L 100 124 L 88 102 L 0 102 Z"),
        "de_train" => (
            Color.FromRgb(0x14, 0x1C, 0x28),
            Color.FromRgb(0x26, 0x2B, 0x38),
            Color.FromRgb(0x60, 0xA5, 0xFA),
            "M 0 110 L 32 110 L 32 76 L 148 76 L 148 110 L 178 110 L 178 66 L 294 66 L 294 110 L 330 110 L 330 80 L 440 80 L 440 140 L 0 140 Z"),
        _ => (
            Color.FromRgb(0x12, 0x1C, 0x2A),
            Color.FromRgb(0x18, 0x28, 0x3A),
            Color.FromRgb(0x5E, 0xEA, 0xD4),
            "M 0 112 L 88 112 L 122 80 L 182 80 L 210 56 L 268 56 L 296 86 L 368 86 L 404 106 L 440 106 L 440 140 L 0 140 Z")
    };

    private static DrawingImage BuildPanoramicVectorBanner(string mapKey)
    {
        var (top, bottom, accent, silhouetteData) = ResolveMapVisualTheme(mapKey);
        var group = new DrawingGroup();

        var skyBrush = new LinearGradientBrush(top, bottom, new Point(0, 0), new Point(1, 1));
        skyBrush.Freeze();
        group.Children.Add(new GeometryDrawing(skyBrush, null, new RectangleGeometry(new Rect(0, 0, 440, 140))));

        // Sutil grelha tática
        var gridColor = Color.FromArgb(24, accent.R, accent.G, accent.B);
        var gridPen = new Pen(new SolidColorBrush(gridColor), 1);
        gridPen.Freeze();
        for (int x = 44; x < 440; x += 66)
            group.Children.Add(new GeometryDrawing(null, gridPen, new LineGeometry(new Point(x, 0), new Point(x, 140))));
        for (int y = 35; y < 140; y += 35)
            group.Children.Add(new GeometryDrawing(null, gridPen, new LineGeometry(new Point(0, y), new Point(440, y))));

        // Halo discreto de horizonte
        var glowBrush = new RadialGradientBrush(
            Color.FromArgb(52, accent.R, accent.G, accent.B),
            Color.FromArgb(0, accent.R, accent.G, accent.B));
        glowBrush.Freeze();
        group.Children.Add(new GeometryDrawing(glowBrush, null, new EllipseGeometry(new Point(320, 68), 160, 80)));

        // Silhueta arquitetónica / topográfica do mapa
        var silBrush = new SolidColorBrush(Color.FromArgb(190, 0x0B, 0x10, 0x18));
        silBrush.Freeze();
        var silPen = new Pen(new SolidColorBrush(Color.FromArgb(110, accent.R, accent.G, accent.B)), 1.4);
        silPen.Freeze();
        var silhouette = Geometry.Parse(silhouetteData);
        silhouette.Freeze();
        group.Children.Add(new GeometryDrawing(silBrush, silPen, silhouette));

        var drawingImage = new DrawingImage(group);
        drawingImage.Freeze();
        return drawingImage;
    }
}
