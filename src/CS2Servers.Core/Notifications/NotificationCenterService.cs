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
    public const int CurrentSchemaVersion = 2;
    public const string LegacyBackupFileName = "notifications.pre-v2.2.16.bak.json";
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
            var loaded = await ReadInternalWithSchemaAsync(token).ConfigureAwait(false);
            if (loaded.OriginalSchemaVersion < CurrentSchemaVersion && loaded.Document.Items.Count > 0)
            {
                await BackupLegacyFileAsync(token).ConfigureAwait(false);
                var consolidated = ConsolidateLegacyDuplicates(loaded.Document.Items);
                doc = ApplyRetentionInternal(loaded.Document with { SchemaVersion = CurrentSchemaVersion, Items = consolidated }, timeProvider.GetUtcNow());
                await WriteInternalAsync(doc, token).ConfigureAwait(false);
            }
            else if (loaded.OriginalSchemaVersion < CurrentSchemaVersion)
            {
                doc = ApplyRetentionInternal(loaded.Document with { SchemaVersion = CurrentSchemaVersion }, timeProvider.GetUtcNow());
                await WriteInternalAsync(doc, token).ConfigureAwait(false);
            }
            else
            {
                doc = ApplyRetentionInternal(loaded.Document, timeProvider.GetUtcNow());
            }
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
        string? errorCode = null,
        string? displaySourceName = null,
        string? integrationId = null,
        CancellationToken token = default)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        string safeTitle = SensitiveDataSanitizer.SanitizeText(title);
        string safeDesc = SensitiveDataSanitizer.SanitizeText(description);
        string safeErrCode = (errorCode ?? string.Empty).Trim().ToUpperInvariant();
        string key = string.IsNullOrWhiteSpace(deduplicationKey)
            ? BuildStableKey(source, category, instanceOrComponentId, integrationId, safeErrCode, safeTitle)
            : deduplicationKey.Trim();
        string corr = string.IsNullOrWhiteSpace(correlationId) ? Guid.NewGuid().ToString("N")[..12] : correlationId.Trim();

        NotificationItemDto result;
        bool shouldDispatchExternal = false;

        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var items = doc.Items.ToList();
            int existingIdx = -1;

            bool treatAsPersistentIncident = isResolvableAlert || category >= NotificationCategory.Warning;
            if (treatAsPersistentIncident)
            {
                // Deduplicate any open/unresolved incident with the same stable key regardless of elapsed time.
                // Resolved incidents are NOT matched, so a recurrence after resolution creates a fresh occurrence.
                existingIdx = items.FindLastIndex(n =>
                    n.DeduplicationKey.Equals(key, StringComparison.OrdinalIgnoreCase) &&
                    n.ResolutionState != AlertResolutionState.Resolved &&
                    !n.IsArchived);
            }
            else
            {
                existingIdx = items.FindLastIndex(n =>
                    n.DeduplicationKey.Equals(key, StringComparison.OrdinalIgnoreCase) &&
                    n.Category == category &&
                    !n.IsArchived &&
                    (now - n.LastOccurrenceUtc) <= TimeSpan.FromMinutes(15));
            }

            if (existingIdx >= 0)
            {
                var existing = items[existingIdx];
                var upgradedCategory = category > existing.Category ? category : existing.Category;
                // Preserve FirstOccurrenceUtc AND IsRead so repeated heartbeats never re-increment the bell counter.
                result = existing with
                {
                    Title = safeTitle,
                    Description = safeDesc,
                    Category = upgradedCategory,
                    LastOccurrenceUtc = now,
                    OccurrenceCount = existing.OccurrenceCount + 1,
                    CorrelationId = corr,
                    TargetModule = targetModule ?? existing.TargetModule,
                    ErrorCode = string.IsNullOrEmpty(safeErrCode) ? existing.ErrorCode : safeErrCode,
                    DisplaySourceName = displaySourceName ?? existing.DisplaySourceName,
                    IntegrationId = integrationId ?? existing.IntegrationId,
                    ResolutionState = isResolvableAlert ? AlertResolutionState.Active : existing.ResolutionState,
                    IsArchived = existing.IsArchived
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
                    targetModule,
                    ErrorCode: string.IsNullOrEmpty(safeErrCode) ? null : safeErrCode,
                    DisplaySourceName: displaySourceName,
                    IntegrationId: integrationId);
                items.Add(result);
                shouldDispatchExternal = true;
            }

            doc = ApplyRetentionInternal(doc with { SchemaVersion = CurrentSchemaVersion, Items = items }, now);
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

    public static string BuildStableKey(
        NotificationSource source,
        NotificationCategory category,
        string? instanceId,
        string? integrationId,
        string? errorCode,
        string fallbackTitle)
    {
        var parts = new List<string> { source.ToString() };
        if (!string.IsNullOrWhiteSpace(integrationId)) parts.Add($"int:{integrationId.Trim()}");
        if (!string.IsNullOrWhiteSpace(instanceId)) parts.Add($"inst:{instanceId.Trim()}");
        if (!string.IsNullOrWhiteSpace(errorCode)) parts.Add($"err:{errorCode.Trim().ToUpperInvariant()}");
        else parts.Add($"{category}:{fallbackTitle.Trim()}");
        return string.Join(':', parts).ToLowerInvariant();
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
                        IsRead = true,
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

    public async Task<int> ResolveByPrefixAsync(
        string deduplicationKeyPrefix,
        string? resolutionNote = null,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(deduplicationKeyPrefix))
            return 0;

        string prefix = deduplicationKeyPrefix.Trim();
        DateTimeOffset now = timeProvider.GetUtcNow();
        int count = 0;

        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var items = doc.Items.ToList();
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item.DeduplicationKey.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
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
                        IsRead = true,
                        Description = desc
                    };
                    count++;
                }
            }

            if (count > 0)
            {
                doc = ApplyRetentionInternal(doc with { Items = items }, now);
                await WriteInternalAsync(doc, token).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }

        if (count > 0)
            Changed?.Invoke();
        return count;
    }

    public async Task<int> ClearResolvedAsync(CancellationToken token = default)
    {
        int removed = 0;
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var items = doc.Items.ToList();
            removed = items.RemoveAll(n => n.ResolutionState == AlertResolutionState.Resolved);
            if (removed > 0)
            {
                doc = doc with { Items = items };
                await WriteInternalAsync(doc, token).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }

        if (removed > 0)
            Changed?.Invoke();
        return removed;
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

        int unreadCount = all.Count(n => !n.IsRead && !n.IsArchived && n.ResolutionState != AlertResolutionState.Resolved);
        int activeProblems = all.Count(n => !n.IsArchived && n.ResolutionState == AlertResolutionState.Active);
        int activeCritical = all.Count(n => !n.IsArchived && n.ResolutionState == AlertResolutionState.Active && n.Category == NotificationCategory.Critical);
        int activeError = all.Count(n => !n.IsArchived && n.ResolutionState == AlertResolutionState.Active && n.Category == NotificationCategory.Error);
        int activeWarning = all.Count(n => !n.IsArchived && n.ResolutionState == AlertResolutionState.Active && n.Category == NotificationCategory.Warning);

        IEnumerable<NotificationItemDto> filtered = all;
        if (!request.IncludeArchived)
            filtered = filtered.Where(n => !n.IsArchived);
        if (request.UnreadOnly)
            filtered = filtered.Where(n => !n.IsRead && n.ResolutionState != AlertResolutionState.Resolved);
        if (!string.IsNullOrWhiteSpace(request.StatusFilter))
        {
            filtered = request.StatusFilter.Trim().ToLowerInvariant() switch
            {
                "unread" => filtered.Where(n => !n.IsRead && n.ResolutionState != AlertResolutionState.Resolved),
                "active" => filtered.Where(n => n.ResolutionState == AlertResolutionState.Active),
                "resolved" => filtered.Where(n => n.ResolutionState == AlertResolutionState.Resolved),
                _ => filtered
            };
        }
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
                (n.DisplaySourceName?.Contains(q, StringComparison.OrdinalIgnoreCase) == true) ||
                (n.ErrorCode?.Contains(q, StringComparison.OrdinalIgnoreCase) == true) ||
                n.CorrelationId.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        var ordered = filtered
            .OrderByDescending(n => n.ResolutionState == AlertResolutionState.Active && n.Category >= NotificationCategory.Error)
            .ThenByDescending(n => n.ResolutionState == AlertResolutionState.Active)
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
            totalPages,
            activeProblems);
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

    private static IReadOnlyList<NotificationItemDto> ConsolidateLegacyDuplicates(IReadOnlyList<NotificationItemDto> rawItems)
    {
        var result = new List<NotificationItemDto>(rawItems.Count);
        var groupedBySignature = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in rawItems.OrderBy(i => i.FirstOccurrenceUtc))
        {
            bool isConsolidatable = item.ResolutionState != AlertResolutionState.Resolved
                && (item.Category >= NotificationCategory.Warning || item.DeduplicationKey.StartsWith("worker-startup-", StringComparison.OrdinalIgnoreCase));

            if (!isConsolidatable)
            {
                result.Add(item);
                continue;
            }

            string normalizedKey = NormalizeLegacyDeduplicationKey(item);
            string groupSignature = $"{item.Source}|{item.InstanceOrComponentId ?? "global"}|{normalizedKey}|{item.IsArchived}";

            if (groupedBySignature.TryGetValue(groupSignature, out int existingIdx))
            {
                var existing = result[existingIdx];
                var merged = existing with
                {
                    DeduplicationKey = normalizedKey,
                    Title = item.Title,
                    Description = item.Description,
                    Category = item.Category > existing.Category ? item.Category : existing.Category,
                    FirstOccurrenceUtc = item.FirstOccurrenceUtc < existing.FirstOccurrenceUtc ? item.FirstOccurrenceUtc : existing.FirstOccurrenceUtc,
                    LastOccurrenceUtc = item.LastOccurrenceUtc > existing.LastOccurrenceUtc ? item.LastOccurrenceUtc : existing.LastOccurrenceUtc,
                    OccurrenceCount = existing.OccurrenceCount + Math.Max(1, item.OccurrenceCount),
                    // Preserve read state only if ALL merged occurrences were read.
                    IsRead = existing.IsRead && item.IsRead,
                    ResolutionState = existing.ResolutionState == AlertResolutionState.Active || item.ResolutionState == AlertResolutionState.Active
                        ? AlertResolutionState.Active
                        : existing.ResolutionState,
                    ErrorCode = item.ErrorCode ?? existing.ErrorCode,
                    DisplaySourceName = item.DisplaySourceName ?? existing.DisplaySourceName,
                    IntegrationId = item.IntegrationId ?? existing.IntegrationId
                };
                result[existingIdx] = merged;
            }
            else
            {
                groupedBySignature[groupSignature] = result.Count;
                result.Add(item with { DeduplicationKey = normalizedKey });
            }
        }

        return result;
    }

    private static string NormalizeLegacyDeduplicationKey(NotificationItemDto item)
    {
        string key = item.DeduplicationKey ?? string.Empty;
        if (key.StartsWith("worker-startup-", StringComparison.OrdinalIgnoreCase))
            return "worker-startup";
        return key.Trim();
    }

    private async Task BackupLegacyFileAsync(CancellationToken token)
    {
        try
        {
            if (!File.Exists(filePath)) return;
            string legacyBak = Path.Combine(Path.GetDirectoryName(filePath)!, LegacyBackupFileName);
            if (!File.Exists(legacyBak))
            {
                await using var src = File.OpenRead(filePath);
                await using var dst = File.Create(legacyBak);
                await src.CopyToAsync(dst, token).ConfigureAwait(false);
            }
        }
        catch { }
    }

    private async Task<(int OriginalSchemaVersion, NotificationStoreDocument Document)> ReadInternalWithSchemaAsync(CancellationToken token)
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
                    return (parsed.SchemaVersion, parsed with
                    {
                        Retention = parsed.Retention ?? new NotificationRetentionSettingsDto(),
                        Items = parsed.Items ?? []
                    });
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException) { }
        }

        return (CurrentSchemaVersion, new NotificationStoreDocument(CurrentSchemaVersion, new NotificationRetentionSettingsDto(), []));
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
