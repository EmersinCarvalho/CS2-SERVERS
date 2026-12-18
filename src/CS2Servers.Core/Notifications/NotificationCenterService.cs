using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Contracts;

namespace CS2Servers.Core.Notifications;

public sealed record NotificationStoreDocument(
    int SchemaVersion,
    NotificationRetentionSettingsDto Retention,
    IReadOnlyList<NotificationItemDto> Items);

public sealed class NotificationCenterService
{
    public const int CurrentSchemaVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string filePath;
    private readonly string backupPath;
    private readonly TimeProvider timeProvider;
    private readonly SemaphoreSlim gate = new(1, 1);

    private NotificationStoreDocument doc = new(
        CurrentSchemaVersion,
        new NotificationRetentionSettingsDto(),
        []);
    private Func<NotificationItemDto, Task>? externalAlertHook;

    public event Action? Changed;

    public NotificationCenterService(string profileDirectory, TimeProvider? timeProvider = null)
    {
        string dir = Path.GetFullPath(profileDirectory);
        filePath = Path.Combine(dir, "notifications.json");
        backupPath = filePath + ".bak";
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string StoreFilePath => filePath;

    public void SetExternalAlertHook(Func<NotificationItemDto, Task>? hook) => externalAlertHook = hook;

    public async Task InitializeAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            doc = await ReadInternalAsync(token).ConfigureAwait(false);
            doc = ApplyRetentionInternal(doc, timeProvider.GetUtcNow());
        }
        finally
        {
            gate.Release();
        }
    }

    public NotificationRetentionSettingsDto GetRetentionSettings()
    {
        gate.Wait();
        try { return doc.Retention; }
        finally { gate.Release(); }
    }

    public async Task<NotificationRetentionSettingsDto> SaveRetentionSettingsAsync(
        NotificationRetentionSettingsDto settings,
        CancellationToken token = default)
    {
        var normalized = new NotificationRetentionSettingsDto(
            Math.Clamp(settings.MaxRetainedNotifications, 50, 5000),
            Math.Clamp(settings.RetentionDays, 1, 365),
            settings.ShowDesktopToastBadges);

        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            doc = ApplyRetentionInternal(doc with { Retention = normalized }, timeProvider.GetUtcNow());
            await WriteInternalAsync(doc, token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        Changed?.Invoke();
        return normalized;
    }

    public async Task<NotificationItemDto> RecordOrUpdateAsync(
        string title,
        string description,
        NotificationSource source,
        NotificationCategory category,
        string deduplicationKey,
        bool isResolvableAlert = false,
        string? instanceOrComponentId = null,
        string? correlationId = null,
        string? targetModule = null,
        CancellationToken token = default)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        string safeTitle = SensitiveDataSanitizer.SanitizeText(title);
        string safeDesc = SensitiveDataSanitizer.SanitizeText(description);
        string key = string.IsNullOrWhiteSpace(deduplicationKey)
            ? $"{source}:{category}:{instanceOrComponentId ?? "global"}:{safeTitle}"
            : deduplicationKey.Trim();
        string corr = string.IsNullOrWhiteSpace(correlationId) ? Guid.NewGuid().ToString("N")[..12] : correlationId.Trim();

        NotificationItemDto result;
        bool shouldDispatchExternal = false;

        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var items = doc.Items.ToList();
            int existingIdx = -1;

            if (isResolvableAlert)
            {
                existingIdx = items.FindLastIndex(n =>
                    n.DeduplicationKey.Equals(key, StringComparison.OrdinalIgnoreCase) &&
                    n.ResolutionState == AlertResolutionState.Active);
            }
            else
            {
                existingIdx = items.FindLastIndex(n =>
                    n.DeduplicationKey.Equals(key, StringComparison.OrdinalIgnoreCase) &&
                    n.Category == category &&
                    !n.IsArchived &&
                    (now - n.LastOccurrenceUtc) <= TimeSpan.FromMinutes(5));
            }

            if (existingIdx >= 0)
            {
                var existing = items[existingIdx];
                var upgradedCategory = category > existing.Category ? category : existing.Category;
                result = existing with
                {
                    Title = safeTitle,
                    Description = safeDesc,
                    Category = upgradedCategory,
                    LastOccurrenceUtc = now,
                    OccurrenceCount = existing.OccurrenceCount + 1,
                    CorrelationId = corr,
                    TargetModule = targetModule ?? existing.TargetModule,
                    IsArchived = upgradedCategory >= NotificationCategory.Error ? false : existing.IsArchived
                };
                items[existingIdx] = result;
            }
            else
            {
                result = new NotificationItemDto(
                    Guid.NewGuid().ToString("N")[..12],
                    safeTitle,
                    safeDesc,
                    source,
                    category,
                    key,
                    now,
                    now,
                    1,
                    instanceOrComponentId,
                    corr,
                    IsRead: false,
                    IsArchived: false,
                    isResolvableAlert ? AlertResolutionState.Active : AlertResolutionState.NotApplicable,
                    ResolvedAtUtc: null,
                    targetModule);
                items.Add(result);
                shouldDispatchExternal = true;
            }

            doc = ApplyRetentionInternal(doc with { Items = items }, now);
            await WriteInternalAsync(doc, token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        Changed?.Invoke();

        if (shouldDispatchExternal && externalAlertHook is not null)
        {
            try { await externalAlertHook(result).ConfigureAwait(false); }
            catch { /* External notification failures must never interrupt Worker operation */ }
        }

        return result;
    }

    public async Task<bool> ResolveByKeyAsync(string deduplicationKey, string? resolutionNote = null, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(deduplicationKey))
            return false;

        DateTimeOffset now = timeProvider.GetUtcNow();
        bool changed = false;

        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var items = doc.Items.ToList();
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item.DeduplicationKey.Equals(deduplicationKey.Trim(), StringComparison.OrdinalIgnoreCase) &&
                    item.ResolutionState == AlertResolutionState.Active)
                {
                    string safeNote = SensitiveDataSanitizer.SanitizeText(resolutionNote);
                    string desc = string.IsNullOrWhiteSpace(safeNote)
                        ? item.Description
                        : $"{item.Description} [Resolvido: {safeNote}]";
                    items[i] = item with
                    {
                        ResolutionState = AlertResolutionState.Resolved,
                        ResolvedAtUtc = now,
                        LastOccurrenceUtc = now,
                        Description = desc
                    };
                    changed = true;
                }
            }

            if (changed)
            {
                doc = ApplyRetentionInternal(doc with { Items = items }, now);
                await WriteInternalAsync(doc, token).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }

        if (changed)
            Changed?.Invoke();
        return changed;
    }

    public async Task<bool> MarkReadAsync(string id, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        bool changed = false;

        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var items = doc.Items.ToList();
            int idx = items.FindIndex(n => n.Id == id);
            if (idx >= 0 && !items[idx].IsRead)
            {
                // Marking read NEVER resolves an active operational failure.
                items[idx] = items[idx] with { IsRead = true };
                doc = doc with { Items = items };
                await WriteInternalAsync(doc, token).ConfigureAwait(false);
                changed = true;
            }
        }
        finally
        {
            gate.Release();
        }

        if (changed) Changed?.Invoke();
        return changed;
    }

    public async Task<int> MarkAllReadAsync(CancellationToken token = default)
    {
        int count = 0;
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var items = doc.Items.ToList();
            for (int i = 0; i < items.Count; i++)
            {
                if (!items[i].IsRead)
                {
                    items[i] = items[i] with { IsRead = true };
                    count++;
                }
            }
            if (count > 0)
            {
                doc = doc with { Items = items };
                await WriteInternalAsync(doc, token).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }

        if (count > 0) Changed?.Invoke();
        return count;
    }

    public async Task<bool> ArchiveAsync(string id, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        bool changed = false;

        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var items = doc.Items.ToList();
            int idx = items.FindIndex(n => n.Id == id);
            if (idx >= 0 && !items[idx].IsArchived)
            {
                items[idx] = items[idx] with { IsArchived = true, IsRead = true };
                doc = doc with { Items = items };
                await WriteInternalAsync(doc, token).ConfigureAwait(false);
                changed = true;
            }
        }
        finally
        {
            gate.Release();
        }

        if (changed) Changed?.Invoke();
        return changed;
    }

    public IReadOnlyList<NotificationItemDto> GetAllSnapshot()
    {
        gate.Wait();
        try { return doc.Items.ToArray(); }
        finally { gate.Release(); }
    }

    public NotificationQueryResponse Query(NotificationQueryRequest request)
    {
        gate.Wait();
        IReadOnlyList<NotificationItemDto> all;
        try { all = doc.Items.ToArray(); }
        finally { gate.Release(); }

        int unreadCount = all.Count(n => !n.IsRead && !n.IsArchived);
        int activeCritical = all.Count(n => n.ResolutionState == AlertResolutionState.Active && n.Category == NotificationCategory.Critical);
        int activeError = all.Count(n => n.ResolutionState == AlertResolutionState.Active && n.Category == NotificationCategory.Error);
        int activeWarning = all.Count(n => n.ResolutionState == AlertResolutionState.Active && n.Category == NotificationCategory.Warning);

        IEnumerable<NotificationItemDto> filtered = all;
        if (!request.IncludeArchived)
            filtered = filtered.Where(n => !n.IsArchived);
        if (request.UnreadOnly)
            filtered = filtered.Where(n => !n.IsRead);
        if (request.Category.HasValue)
            filtered = filtered.Where(n => n.Category == request.Category.Value);
        if (request.Source.HasValue)
            filtered = filtered.Where(n => n.Source == request.Source.Value);
        if (!string.IsNullOrWhiteSpace(request.SearchText))
        {
            string q = request.SearchText.Trim();
            filtered = filtered.Where(n =>
                n.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                n.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (n.InstanceOrComponentId?.Contains(q, StringComparison.OrdinalIgnoreCase) == true) ||
                n.CorrelationId.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        var ordered = filtered
            .OrderByDescending(n => n.ResolutionState == AlertResolutionState.Active && n.Category >= NotificationCategory.Error)
            .ThenByDescending(n => n.LastOccurrenceUtc)
            .ToArray();

        int pageSize = Math.Clamp(request.PageSize, 1, 200);
        int totalCount = ordered.Length;
        int totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)pageSize));
        int page = Math.Clamp(request.Page, 1, totalPages);
        var paged = ordered.Skip((page - 1) * pageSize).Take(pageSize).ToArray();

        return new NotificationQueryResponse(
            paged,
            totalCount,
            unreadCount,
            activeCritical,
            activeError,
            activeWarning,
            page,
            pageSize,
            totalPages);
    }

    private static NotificationStoreDocument ApplyRetentionInternal(NotificationStoreDocument current, DateTimeOffset now)
    {
        int maxCount = Math.Clamp(current.Retention.MaxRetainedNotifications, 50, 5000);
        int days = Math.Clamp(current.Retention.RetentionDays, 1, 365);
        DateTimeOffset cutoff = now.AddDays(-days);

        // Keep active Critical/Error alerts regardless of age; prune old resolved/informational items first
        var retained = current.Items
            .Where(n =>
                (n.ResolutionState == AlertResolutionState.Active && n.Category >= NotificationCategory.Warning) ||
                n.LastOccurrenceUtc >= cutoff)
            .ToList();

        if (retained.Count > maxCount)
        {
            var mustKeep = retained
                .Where(n => n.ResolutionState == AlertResolutionState.Active && n.Category >= NotificationCategory.Critical)
                .ToList();

            int slotsRemaining = Math.Max(0, maxCount - mustKeep.Count);
            var others = retained
                .Except(mustKeep)
                .OrderByDescending(n => n.ResolutionState == AlertResolutionState.Active)
                .ThenByDescending(n => !n.IsArchived)
                .ThenByDescending(n => n.LastOccurrenceUtc)
                .Take(slotsRemaining)
                .ToList();

            retained = mustKeep.Concat(others)
                .OrderBy(n => n.FirstOccurrenceUtc)
                .ToList();
        }

        return current with { SchemaVersion = CurrentSchemaVersion, Items = retained };
    }

    private async Task<NotificationStoreDocument> ReadInternalAsync(CancellationToken token)
    {
        foreach (string candidate in new[] { filePath, backupPath })
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                string raw = await File.ReadAllTextAsync(candidate, token).ConfigureAwait(false);
                var parsed = JsonSerializer.Deserialize<NotificationStoreDocument>(raw, JsonOptions);
                if (parsed is not null)
                {
                    return parsed with
                    {
                        SchemaVersion = CurrentSchemaVersion,
                        Retention = parsed.Retention ?? new NotificationRetentionSettingsDto(),
                        Items = parsed.Items ?? []
                    };
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException) { }
        }

        return new NotificationStoreDocument(CurrentSchemaVersion, new NotificationRetentionSettingsDto(), []);
    }

    private async Task WriteInternalAsync(NotificationStoreDocument document, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        string tmp = filePath + ".tmp";
        string json = JsonSerializer.Serialize(document, JsonOptions);
        await File.WriteAllTextAsync(tmp, json, new UTF8Encoding(false), token).ConfigureAwait(false);
        if (File.Exists(filePath))
            File.Copy(filePath, backupPath, overwrite: true);
        File.Move(tmp, filePath, overwrite: true);
    }
}
