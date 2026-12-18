using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Maps;

public sealed record WorkshopBatchQueryResult(
    IReadOnlyDictionary<string, WorkshopItemMetadata> Found,
    IReadOnlySet<string> UnavailableIds);

public sealed partial class SteamWorkshopService
{
    [GeneratedRegex(@"^[1-9]\d{0,14}$")]
    private static partial Regex WorkshopIdRegex();

    [GeneratedRegex(@"[?&]id=([1-9]\d{0,14})(?:&|$)", RegexOptions.IgnoreCase)]
    private static partial Regex QueryIdRegex();

    private const string PublishedFileDetailsUrl = "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/";
    private const string CollectionDetailsUrl = "https://api.steampowered.com/ISteamRemoteStorage/GetCollectionDetails/v1/";

    private readonly HttpClient http;
    private readonly IProcessRunner runner;
    private readonly ConcurrentDictionary<string, byte> activeDownloads = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim libraryGate = new(1, 1);
    private long requestsSent;

    public SteamWorkshopService(HttpClient? httpClient = null, IProcessRunner? processRunner = null)
    {
        http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        runner = processRunner ?? new ProcessRunner();
    }

    public HttpCacheStats GetHttpStats() => new(Interlocked.Read(ref requestsSent), 0, 0);

    public IReadOnlySet<string> GetActiveDownloadsSnapshot() =>
        new HashSet<string>(activeDownloads.Keys, StringComparer.Ordinal);

    public static bool IsValidWorkshopId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && WorkshopIdRegex().IsMatch(id.Trim());

    public static string ParseWorkshopInput(string? input)
    {
        string raw = (input ?? "").Trim();
        if (raw.Length == 0)
            throw new ArgumentException("Indique um ID numérico ou URL do Steam Workshop.");

        if (WorkshopIdRegex().IsMatch(raw))
            return raw;

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            !string.Equals(uri.Host, "steamcommunity.com", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("URL inválido. Utilize https://steamcommunity.com/sharedfiles/filedetails/?id=<ID> ou apenas o ID numérico.");
        }

        if (!uri.AbsolutePath.StartsWith("/sharedfiles/filedetails", StringComparison.OrdinalIgnoreCase) &&
            !uri.AbsolutePath.StartsWith("/workshop/filedetails", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("O URL do Steam Workshop deve apontar para filedetails/?id=<ID>.");
        }

        var match = QueryIdRegex().Match(uri.Query);
        if (!match.Success)
            throw new ArgumentException("Não foi encontrado um parâmetro ?id=<ID> válido no URL.");

        return match.Groups[1].Value;
    }

    public static Uri BuildWorkshopPageUri(string workshopId)
    {
        if (!IsValidWorkshopId(workshopId))
            throw new ArgumentException("ID do Workshop inválido.");
        return new Uri($"https://steamcommunity.com/sharedfiles/filedetails/?id={workshopId}");
    }

    public async Task<IReadOnlyList<WorkshopItemMetadata>> FetchMetadataAsync(
        string inputOrId,
        CancellationToken token = default)
    {
        string id = ParseWorkshopInput(inputOrId);
        var items = await FetchPublishedFileDetailsAsync([id], token);
        if (items.Count == 0)
            throw new IOException($"O item Workshop {id} não foi encontrado ou está privado.");

        var primary = items[0];
        if (primary.AppId != 0 && primary.AppId != 730)
            throw new InvalidDataException($"O item Workshop {id} pertence ao AppID {primary.AppId}, não ao CS2 (730).");

        var results = new List<WorkshopItemMetadata> { primary };

        // Check if item is a collection (either file_type == 2 or CollectionDetails returns children)
        var children = await FetchCollectionChildrenAsync(id, token);
        if (children.Count > 0)
        {
            results[0] = primary with { IsCollection = true, ChildrenIds = children };
            var childDetails = await FetchPublishedFileDetailsAsync(children, token);
            foreach (var child in childDetails)
            {
                if (child.AppId == 0 || child.AppId == 730)
                    results.Add(child);
            }
        }

        return results;
    }

    public async Task<WorkshopOperationProgress> DownloadOrUpdateAsync(
        Installation installation,
        string workshopId,
        IProgress<WorkshopOperationProgress>? progress = null,
        CancellationToken token = default)
    {
        if (!IsValidWorkshopId(workshopId))
            throw new ArgumentException("ID do Workshop inválido.");

        if (!activeDownloads.TryAdd(workshopId, 0))
            throw new InvalidOperationException($"Já existe uma transferência em curso para o item Workshop {workshopId}.");

        try
        {
            installation.PrepareRoot();
            string steam = Path.Combine(installation.SteamDirectory, "steamcmd.exe");
            if (!File.Exists(steam) || new FileInfo(steam).Length == 0)
                throw new IOException("SteamCMD ausente. Prepare a base CS2 primeiro em 'Base CS2'.");

            using var runtimeLease = installation.AcquireRuntime();
            progress?.Report(new WorkshopOperationProgress(workshopId, WorkshopOperationState.Downloading, $"A transferir Workshop {workshopId} via SteamCMD…", null));

            bool confirmedSuccess = false;
            int code = await runner.RunAsync(
                steam,
                installation.SteamDirectory,
                [
                    "+@ShutdownOnFailedCommand", "1",
                    "+@NoPromptForPassword", "1",
                    "+force_install_dir", installation.BaseDirectory,
                    "+login", "anonymous",
                    "+workshop_download_item", "730", workshopId,
                    "+quit"
                ],
                line =>
                {
                    if (line.Contains($"Success. Downloaded item {workshopId}", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("Success! App '730'", StringComparison.OrdinalIgnoreCase))
                        confirmedSuccess = true;

                    var pctMatch = Regex.Match(line, @"progress:\s*([0-9.]+)", RegexOptions.IgnoreCase);
                    if (pctMatch.Success && double.TryParse(pctMatch.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double pct))
                    {
                        progress?.Report(new WorkshopOperationProgress(workshopId, WorkshopOperationState.Downloading, $"Workshop {workshopId}: {pct:F1}%", pct));
                    }
                },
                token);

            string itemDir = Path.Combine(MapCatalogService.GetWorkshopContentDirectory(installation.BaseDirectory), workshopId);
            bool hasVpk = Directory.Exists(itemDir) && Directory.EnumerateFiles(itemDir, "*.vpk", SearchOption.AllDirectories).Any();

            if (code != 0 || (!confirmedSuccess && !hasVpk) || !hasVpk)
            {
                CleanupPartialWorkshopTransfer(installation.BaseDirectory, workshopId);
                string errMsg = $"Falha ao transferir item Workshop {workshopId} (código {code}). Verifique a ligação e o ID.";
                var failed = new WorkshopOperationProgress(workshopId, WorkshopOperationState.Failed, errMsg, null);
                progress?.Report(failed);
                return failed;
            }

            var done = new WorkshopOperationProgress(workshopId, WorkshopOperationState.Completed, $"Item Workshop {workshopId} instalado e verificado.", 100);
            progress?.Report(done);
            return done;
        }
        catch (OperationCanceledException)
        {
            CleanupPartialWorkshopTransfer(installation.BaseDirectory, workshopId);
            var cancelled = new WorkshopOperationProgress(workshopId, WorkshopOperationState.Cancelled, $"Transferência do item {workshopId} cancelada.", null);
            progress?.Report(cancelled);
            return cancelled;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            CleanupPartialWorkshopTransfer(installation.BaseDirectory, workshopId);
            var failed = new WorkshopOperationProgress(workshopId, WorkshopOperationState.Failed, ex is IOException ? ex.Message : $"Erro ao executar SteamCMD para {workshopId}.", null);
            progress?.Report(failed);
            return failed;
        }
        finally
        {
            activeDownloads.TryRemove(workshopId, out _);
        }
    }

    private static void CleanupPartialWorkshopTransfer(string baseDirectory, string workshopId)
    {
        if (!IsValidWorkshopId(workshopId)) return;
        foreach (string sub in new[] { "downloads", "temp" })
        {
            try
            {
                string root = Path.GetFullPath(Path.Combine(baseDirectory, "steamapps", "workshop", sub, "730")) + Path.DirectorySeparatorChar;
                string target = Path.GetFullPath(Path.Combine(root, workshopId));
                if (target.StartsWith(root, StringComparison.OrdinalIgnoreCase) && Directory.Exists(target))
                    Directory.Delete(target, true);
            }
            catch { }
        }
    }

    public async Task<Dictionary<string, WorkshopItemMetadata>> LoadLibraryAsync(string installationRoot, CancellationToken token = default)
    {
        string path = Path.Combine(installationRoot, "workshop-library.json");
        if (!File.Exists(path)) return new(StringComparer.Ordinal);
        await libraryGate.WaitAsync(token);
        try
        {
            var list = JsonSerializer.Deserialize<List<WorkshopItemMetadata>>(await File.ReadAllTextAsync(path, token)) ?? [];
            return list.ToDictionary(m => m.WorkshopId, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new(StringComparer.Ordinal);
        }
        finally
        {
            libraryGate.Release();
        }
    }

    public async Task SaveLibraryItemsAsync(string installationRoot, IEnumerable<WorkshopItemMetadata> items, CancellationToken token = default)
    {
        Directory.CreateDirectory(installationRoot);
        string path = Path.Combine(installationRoot, "workshop-library.json");
        await libraryGate.WaitAsync(token);
        try
        {
            var existing = File.Exists(path)
                ? (JsonSerializer.Deserialize<List<WorkshopItemMetadata>>(await File.ReadAllTextAsync(path, token)) ?? [])
                    .ToDictionary(m => m.WorkshopId, StringComparer.Ordinal)
                : new Dictionary<string, WorkshopItemMetadata>(StringComparer.Ordinal);

            foreach (var item in items)
                existing[item.WorkshopId] = item;

            string tmp = path + ".tmp";
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(existing.Values.ToArray(), new JsonSerializerOptions { WriteIndented = true }), token);
            File.Move(tmp, path, true);
        }
        finally
        {
            libraryGate.Release();
        }
    }

    public async Task<WorkshopBatchQueryResult> FetchPublishedFileQueryAsync(IReadOnlyList<string> ids, CancellationToken token = default)
    {
        var found = new Dictionary<string, WorkshopItemMetadata>(StringComparer.Ordinal);
        var unavailable = new HashSet<string>(StringComparer.Ordinal);
        if (ids.Count == 0)
            return new WorkshopBatchQueryResult(found, unavailable);

        foreach (var chunk in ids.Where(IsValidWorkshopId).Distinct(StringComparer.Ordinal).Chunk(50))
        {
            var fields = new List<KeyValuePair<string, string>> { new("itemcount", chunk.Length.ToString()) };
            for (int i = 0; i < chunk.Length; i++)
                fields.Add(new($"publishedfileids[{i}]", chunk[i]));

            using var content = new FormUrlEncodedContent(fields);
            Interlocked.Increment(ref requestsSent);
            HttpResponseMessage response;
            try
            {
                response = await http.PostAsync(PublishedFileDetailsUrl, content, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new HttpRequestException("Tempo limite excedido ao consultar Steam Workshop API.");
            }

            using (response)
            {
                response.EnsureSuccessStatusCode();
                string json = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("response", out var resp) ||
                    !resp.TryGetProperty("publishedfiledetails", out var details) ||
                    details.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var seenInResp = new HashSet<string>(StringComparer.Ordinal);
                foreach (var el in details.EnumerateArray())
                {
                    string wid = el.TryGetProperty("publishedfileid", out var idEl) ? (idEl.GetString() ?? "") : "";
                    if (!IsValidWorkshopId(wid)) continue;
                    seenInResp.Add(wid);

                    if (el.TryGetProperty("result", out var resCode) && resCode.TryGetInt32(out int rc) && rc != 1)
                    {
                        unavailable.Add(wid);
                        continue;
                    }

                    string title = el.TryGetProperty("title", out var tEl) && !string.IsNullOrWhiteSpace(tEl.GetString())
                        ? tEl.GetString()!.Trim() : $"Workshop {wid}";
                    string author = el.TryGetProperty("creator", out var cEl) && !string.IsNullOrWhiteSpace(cEl.GetString())
                        ? cEl.GetString()!.Trim() : "Desconhecido";
                    string? thumb = el.TryGetProperty("preview_url", out var pEl) && Uri.TryCreate(pEl.GetString(), UriKind.Absolute, out var thumbUri) &&
                        (thumbUri.Scheme == Uri.UriSchemeHttps || thumbUri.Scheme == Uri.UriSchemeHttp)
                        ? thumbUri.ToString() : null;

                    long size = 0;
                    if (el.TryGetProperty("file_size", out var sEl))
                    {
                        if (sEl.ValueKind == JsonValueKind.Number) sEl.TryGetInt64(out size);
                        else if (sEl.ValueKind == JsonValueKind.String) long.TryParse(sEl.GetString(), out size);
                    }

                    DateTimeOffset? updated = null;
                    if (el.TryGetProperty("time_updated", out var uEl) && uEl.TryGetInt64(out long unix) && unix > 0)
                        updated = DateTimeOffset.FromUnixTimeSeconds(unix);

                    int appId = 0;
                    if (el.TryGetProperty("consumer_app_id", out var appEl))
                        appEl.TryGetInt32(out appId);

                    bool isCollection = el.TryGetProperty("file_type", out var ftEl) && ftEl.TryGetInt32(out int ft) && ft == 2;
                    found[wid] = new WorkshopItemMetadata(wid, title, author, thumb, size, updated, isCollection, [], appId);
                }

                foreach (string queriedId in chunk)
                {
                    if (!seenInResp.Contains(queriedId))
                        unavailable.Add(queriedId);
                }
            }
        }

        return new WorkshopBatchQueryResult(found, unavailable);
    }

    private async Task<List<WorkshopItemMetadata>> FetchPublishedFileDetailsAsync(IReadOnlyList<string> ids, CancellationToken token)
    {
        var query = await FetchPublishedFileQueryAsync(ids, token).ConfigureAwait(false);
        return query.Found.Values.ToList();
    }

    public async Task<IReadOnlyList<string>> FetchCollectionChildrenAsync(string collectionId, CancellationToken token = default)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("collectioncount", "1"),
            new("publishedfileids[0]", collectionId)
        };

        using var content = new FormUrlEncodedContent(fields);
        Interlocked.Increment(ref requestsSent);
        HttpResponseMessage response;
        try
        {
            response = await http.PostAsync(CollectionDetailsUrl, content, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return [];
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode) return [];

            string json = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("response", out var resp) ||
                !resp.TryGetProperty("collectiondetails", out var cols) ||
                cols.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var children = new List<string>();
            foreach (var col in cols.EnumerateArray())
            {
                if (col.TryGetProperty("result", out var resCode) && resCode.TryGetInt32(out int rc) && rc != 1)
                    continue;
                if (!col.TryGetProperty("children", out var chArr) || chArr.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var child in chArr.EnumerateArray())
                {
                    string? cid = child.TryGetProperty("publishedfileid", out var cidEl) ? cidEl.GetString() : null;
                    if (IsValidWorkshopId(cid) && !children.Contains(cid!, StringComparer.Ordinal))
                        children.Add(cid!);
                }
            }

            return children;
        }
    }
}
