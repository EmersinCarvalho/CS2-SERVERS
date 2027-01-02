using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Contracts;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Governance;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Retake;
using CS2Servers.Core.SelfUpdate;

namespace CS2Servers.Core.Notifications;

public sealed class UnifiedHistoryService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string profileDirectory;
    private readonly Func<string?> resolveInstallRoot;
    private readonly NotificationCenterService? notificationCenter;
    private readonly AutomationStore automationStore;
    private readonly MaintenanceQueueStore maintenanceStore;
    private readonly ExtensionHistoryStore extensionHistoryStore;
    private readonly BackupMetadataStore backupMetadataStore;
    private readonly SelfUpdateSettingsStore selfUpdateSettingsStore;
    private readonly OperationDecisionStore operationDecisionStore;
    private readonly AutomaticRetakeStore automaticRetakeStore;

    public UnifiedHistoryService(
        string profileDirectory,
        Func<string?> resolveInstallRoot,
        NotificationCenterService? notificationCenter = null)
    {
        this.profileDirectory = Path.GetFullPath(profileDirectory);
        this.resolveInstallRoot = resolveInstallRoot;
        this.notificationCenter = notificationCenter;
        automationStore = new AutomationStore(this.profileDirectory);
        maintenanceStore = new MaintenanceQueueStore();
        extensionHistoryStore = new ExtensionHistoryStore();
        backupMetadataStore = new BackupMetadataStore(this.profileDirectory);
        selfUpdateSettingsStore = new SelfUpdateSettingsStore(this.profileDirectory);
        operationDecisionStore = new OperationDecisionStore(this.profileDirectory);
        automaticRetakeStore = new AutomaticRetakeStore(this.profileDirectory);
    }

    public async Task<UnifiedHistoryQueryResponse> QueryAsync(UnifiedHistoryQueryRequest request, CancellationToken token = default)
    {
        var all = await CollectProjectionAsync(token).ConfigureAwait(false);
        var filtered = ApplyFilter(all, request);

        int pageSize = Math.Clamp(request.PageSize, 1, 200);
        int totalCount = filtered.Count;
        int totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)pageSize));
        int page = Math.Clamp(request.Page, 1, totalPages);
        var paged = filtered.Skip((page - 1) * pageSize).Take(pageSize).ToArray();

        return new UnifiedHistoryQueryResponse(paged, totalCount, page, pageSize, totalPages);
    }

    public async Task<HistoryExportResponse> ExportAsync(HistoryExportRequest request, CancellationToken token = default)
    {
        var all = await CollectProjectionAsync(token).ConfigureAwait(false);
        var filtered = ApplyFilter(all, request.Filter ?? new UnifiedHistoryQueryRequest());
        string fmt = string.Equals(request.Format, "json", StringComparison.OrdinalIgnoreCase) ? "json" : "csv";
        string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

        if (fmt == "json")
        {
            string rawJson = JsonSerializer.Serialize(filtered, JsonOptions);
            return new HistoryExportResponse(
                "json",
                filtered.Count,
                $"cs2servers-historico-{stamp}.json",
                rawJson);
        }

        var sb = new StringBuilder();
        sb.AppendLine("TimestampUtc,EventType,Origin,Component,InstanceId,PreviousVersion,NewVersion,DurationSeconds,Outcome,FailureReason,CorrelationId,SourceStore,Details");
        foreach (var item in filtered)
        {
            sb.Append(Csv(item.TimestampUtc.ToString("O", CultureInfo.InvariantCulture))).Append(',');
            sb.Append(Csv(item.EventType)).Append(',');
            sb.Append(Csv(item.Origin)).Append(',');
            sb.Append(Csv(item.Component)).Append(',');
            sb.Append(Csv(item.InstanceId ?? "")).Append(',');
            sb.Append(Csv(item.PreviousVersion ?? "")).Append(',');
            sb.Append(Csv(item.NewVersion ?? "")).Append(',');
            sb.Append(Csv(item.DurationSeconds?.ToString("F2", CultureInfo.InvariantCulture) ?? "")).Append(',');
            sb.Append(Csv(item.Outcome)).Append(',');
            sb.Append(Csv(item.FailureReason ?? "")).Append(',');
            sb.Append(Csv(item.CorrelationId)).Append(',');
            sb.Append(Csv(item.SourceStore)).Append(',');
            sb.AppendLine(Csv(item.Details));
        }

        return new HistoryExportResponse(
            "csv",
            filtered.Count,
            $"cs2servers-historico-{stamp}.csv",
            sb.ToString());
    }

    private async Task<List<UnifiedHistoryItemDto>> CollectProjectionAsync(CancellationToken token)
    {
        var list = new List<UnifiedHistoryItemDto>();

        // 1. Automations & Auto-Recovery history
        try
        {
            var autoDoc = await automationStore.LoadAsync(token).ConfigureAwait(false);
            foreach (var h in autoDoc.History)
            {
                bool isRecovery = string.Equals(h.TaskId, "auto-recovery", StringComparison.OrdinalIgnoreCase);
                list.Add(new UnifiedHistoryItemDto(
                    $"auto-{h.Id}",
                    h.FinishedUtc,
                    isRecovery ? "Recuperação automática" : h.Kind.ToString(),
                    "Automática",
                    isRecovery ? "AutoRecovery" : "Agendador",
                    string.IsNullOrWhiteSpace(h.TargetLabel) ? null : h.TargetLabel,
                    null,
                    null,
                    h.Duration.TotalSeconds,
                    h.Status.ToString(),
                    h.Status == AutomationExecutionStatus.Failed ? SensitiveDataSanitizer.SanitizeText(h.Message) : null,
                    h.Id,
                    "automations.json",
                    SensitiveDataSanitizer.SanitizeText($"{h.TaskName}: {h.Message}"),
                    StartedAtUtc: h.StartedUtc,
                    CompletedAtUtc: h.FinishedUtc));
            }
        }
        catch { }

        // 2. Central Maintenance Orchestrator history & active failures
        try
        {
            var mDoc = await maintenanceStore.LoadAsync(profileDirectory, token).ConfigureAwait(false);
            foreach (var m in mDoc.History.Concat(mDoc.Queue))
            {
                double? dur = m.CompletedUtc.HasValue && m.StartedUtc.HasValue
                    ? Math.Max(0, (m.CompletedUtc.Value - m.StartedUtc.Value).TotalSeconds)
                    : null;
                list.Add(new UnifiedHistoryItemDto(
                    $"maint-{m.Id}",
                    m.CompletedUtc ?? m.StartedUtc ?? m.CreatedUtc,
                    m.Kind.ToString(),
                    m.Origin == MaintenanceOperationOrigin.Manual ? "Manual" : "Automática",
                    "Manutenção",
                    m.AffectedInstanceIds.Count > 0 ? string.Join(", ", m.AffectedInstanceIds) : null,
                    null,
                    null,
                    dur,
                    m.State.ToString(),
                    SensitiveDataSanitizer.SanitizeText(m.FailureReason ?? m.DeferReason),
                    m.Id,
                    "maintenance-queue.json",
                    SensitiveDataSanitizer.SanitizeText(m.ResultSummary ?? m.DeferReason ?? m.Title),
                    StartedAtUtc: m.StartedUtc ?? m.CreatedUtc,
                    CompletedAtUtc: m.CompletedUtc));
            }
        }
        catch { }

        // 3. Extensions (Frameworks & Plugins) history from shared base
        try
        {
            string? installRoot = resolveInstallRoot();
            if (!string.IsNullOrWhiteSpace(installRoot) && Directory.Exists(installRoot))
            {
                var extHist = await extensionHistoryStore.LoadAsync(installRoot, token).ConfigureAwait(false);
                int idx = 0;
                foreach (var e in extHist)
                {
                    idx++;
                    bool failed = e.Status.Contains("Falh", StringComparison.OrdinalIgnoreCase) || e.Status.Contains("Erro", StringComparison.OrdinalIgnoreCase);
                    list.Add(new UnifiedHistoryItemDto(
                        $"ext-{e.TimestampUtc.ToUnixTimeMilliseconds()}-{idx}",
                        e.TimestampUtc,
                        e.Operation,
                        "Sistema",
                        "Extensões",
                        null,
                        null,
                        null,
                        null,
                        e.Status,
                        failed ? SensitiveDataSanitizer.SanitizeText(e.Message) : null,
                        $"ext-{idx}",
                        "extensions-history.json",
                        SensitiveDataSanitizer.SanitizeText($"{e.Target}: {e.Message}")));
                }
            }
        }
        catch { }

        // 4. Backups & Restores history
        try
        {
            var bkHist = await backupMetadataStore.LoadHistoryAsync(token).ConfigureAwait(false);
            foreach (var b in bkHist)
            {
                bool failed = b.Status.Contains("Falh", StringComparison.OrdinalIgnoreCase) || b.Status.Contains("Erro", StringComparison.OrdinalIgnoreCase);
                list.Add(new UnifiedHistoryItemDto(
                    $"bk-{b.Id}",
                    b.FinishedUtc,
                    b.Operation,
                    b.BackupName.Contains("Automático", StringComparison.OrdinalIgnoreCase) || b.BackupName.Contains("Pré-atualização", StringComparison.OrdinalIgnoreCase)
                        ? "Automática"
                        : "Manual",
                    "Backups",
                    null,
                    null,
                    null,
                    b.Duration.TotalSeconds,
                    b.Status,
                    failed ? SensitiveDataSanitizer.SanitizeText(b.Message) : null,
                    b.Id,
                    "backup-history.json",
                    SensitiveDataSanitizer.SanitizeText($"{b.BackupName}: {b.Message}")));
            }
        }
        catch { }

        // 5. Manager Self-Update & Rollback / Quarantine history
        try
        {
            var suSettings = await selfUpdateSettingsStore.LoadAsync(token).ConfigureAwait(false);
            int idx = 0;
            foreach (var u in suSettings.History)
            {
                idx++;
                bool failed = u.FinalState is SelfUpdateOperationState.Failed or SelfUpdateOperationState.Quarantined or SelfUpdateOperationState.RecoveryRequired or SelfUpdateOperationState.RolledBack;
                list.Add(new UnifiedHistoryItemDto(
                    $"su-{u.TimestampUtc.ToUnixTimeMilliseconds()}-{idx}",
                    u.TimestampUtc,
                    u.FinalState == SelfUpdateOperationState.RolledBack ? "Rollback" : "Atualização do gestor",
                    "Updater",
                    "Gestor",
                    null,
                    u.PreviousVersion,
                    u.TargetVersion,
                    null,
                    u.FinalState.ToString(),
                    failed ? SensitiveDataSanitizer.SanitizeText(u.Summary) : null,
                    $"su-{u.TargetVersion}-{idx}",
                    "self-update-settings.json",
                    SensitiveDataSanitizer.SanitizeText(u.Summary)));
            }
        }
        catch { }

        // 6. Operation profile decisions (starts, deferrals, retries, pauses, confirmations)
        try
        {
            var decisions = await operationDecisionStore.LoadAsync(token).ConfigureAwait(false);
            foreach (var d in decisions)
            {
                double dur = Math.Max(0, (d.CompletedAtUtc - d.StartedAtUtc).TotalSeconds);
                list.Add(new UnifiedHistoryItemDto(
                    $"dec-{d.Id}",
                    d.CompletedAtUtc,
                    d.Action,
                    d.Origin,
                    "Operação",
                    d.InstanceId,
                    null,
                    null,
                    dur,
                    d.Outcome,
                    !d.Succeeded ? SensitiveDataSanitizer.SanitizeText(d.Reason) : null,
                    d.Id,
                    "operation-decisions.json",
                    SensitiveDataSanitizer.SanitizeText(d.Reason),
                    StartedAtUtc: d.StartedAtUtc,
                    CompletedAtUtc: d.CompletedAtUtc));
            }
        }
        catch { }

        // 7. Automatic Retake transition & reservation history
        try
        {
            var retakeDoc = await automaticRetakeStore.LoadAsync(token).ConfigureAwait(false);
            foreach (var r in retakeDoc.History)
            {
                list.Add(new UnifiedHistoryItemDto(
                    $"retake-{r.Id}",
                    r.TimestampUtc,
                    r.EventKind,
                    "Automática",
                    "Retake automático",
                    r.InstanceId,
                    r.PreviousProfile.ToString(),
                    r.NextProfile.ToString(),
                    r.DurationSeconds,
                    r.Outcome,
                    !r.Succeeded ? SensitiveDataSanitizer.SanitizeText(r.Reason) : null,
                    r.RoomId.HasValue ? $"sala-{r.RoomId.Value}" : r.Id,
                    AutomaticRetakeStore.FileName,
                    SensitiveDataSanitizer.SanitizeText(
                        $"{r.InstanceName} (ID {r.IntegrationId}{(r.RoomId.HasValue ? $" · Sala #{r.RoomId}" : "")}): {r.Reason}")));
            }
        }
        catch { }

        // 8. Lifecycle, Security, Workshop and Worker operational notifications
        if (notificationCenter is not null)
        {
            foreach (var n in notificationCenter.GetAllSnapshot())
            {
                bool includeFromNotifs = n.Source is NotificationSource.Cs2Server
                    or NotificationSource.Security
                    or NotificationSource.Workshop
                    or NotificationSource.Cs2Base
                    or NotificationSource.SteamCmd
                    or NotificationSource.Worker;
                if (!includeFromNotifs)
                    continue;

                list.Add(new UnifiedHistoryItemDto(
                    $"notif-{n.Id}",
                    n.LastOccurrenceUtc,
                    n.Title,
                    "Evento",
                    n.Source.ToString(),
                    n.InstanceOrComponentId,
                    null,
                    null,
                    null,
                    n.Category.ToString(),
                    n.Category >= NotificationCategory.Error ? n.Description : null,
                    n.CorrelationId,
                    "notifications.json",
                    n.OccurrenceCount > 1 ? $"{n.Description} ({n.OccurrenceCount}x)" : n.Description));
            }
        }

        return list;
    }

    private static List<UnifiedHistoryItemDto> ApplyFilter(IEnumerable<UnifiedHistoryItemDto> source, UnifiedHistoryQueryRequest filter)
    {
        IEnumerable<UnifiedHistoryItemDto> q = source;

        if (filter.FromUtc.HasValue)
            q = q.Where(x => x.TimestampUtc >= filter.FromUtc.Value);
        if (filter.ToUtc.HasValue)
            q = q.Where(x => x.TimestampUtc <= filter.ToUtc.Value);
        if (!string.IsNullOrWhiteSpace(filter.EventType) && !filter.EventType.Equals("Todos", StringComparison.OrdinalIgnoreCase))
            q = q.Where(x => x.EventType.Contains(filter.EventType.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(filter.Component) && !filter.Component.Equals("Todos", StringComparison.OrdinalIgnoreCase))
            q = q.Where(x => x.Component.Contains(filter.Component.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(filter.InstanceId))
            q = q.Where(x => x.InstanceId?.Contains(filter.InstanceId.Trim(), StringComparison.OrdinalIgnoreCase) == true);
        if (!string.IsNullOrWhiteSpace(filter.Outcome) && !filter.Outcome.Equals("Todos", StringComparison.OrdinalIgnoreCase))
            q = q.Where(x => x.Outcome.Contains(filter.Outcome.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(filter.Origin) && !filter.Origin.Equals("Todos", StringComparison.OrdinalIgnoreCase))
            q = q.Where(x => x.Origin.Equals(filter.Origin.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(filter.Version))
        {
            string ver = filter.Version.Trim();
            q = q.Where(x =>
                (x.PreviousVersion?.Contains(ver, StringComparison.OrdinalIgnoreCase) == true) ||
                (x.NewVersion?.Contains(ver, StringComparison.OrdinalIgnoreCase) == true));
        }
        if (!string.IsNullOrWhiteSpace(filter.SearchText))
        {
            string txt = filter.SearchText.Trim();
            q = q.Where(x =>
                x.EventType.Contains(txt, StringComparison.OrdinalIgnoreCase) ||
                x.Component.Contains(txt, StringComparison.OrdinalIgnoreCase) ||
                x.Outcome.Contains(txt, StringComparison.OrdinalIgnoreCase) ||
                x.Details.Contains(txt, StringComparison.OrdinalIgnoreCase) ||
                x.CorrelationId.Contains(txt, StringComparison.OrdinalIgnoreCase) ||
                (x.InstanceId?.Contains(txt, StringComparison.OrdinalIgnoreCase) == true) ||
                (x.FailureReason?.Contains(txt, StringComparison.OrdinalIgnoreCase) == true));
        }

        return q.OrderByDescending(x => x.TimestampUtc).ToList();
    }

    private static string Csv(string value)
    {
        string safe = SensitiveDataSanitizer.SanitizeText(value).Replace("\r", " ").Replace("\n", " ");
        // Guard spreadsheet formula injection while escaping CSV quotes
        if (safe.Length > 0 && safe[0] is '=' or '+' or '-' or '@')
            safe = "'" + safe;
        return $"\"{safe.Replace("\"", "\"\"")}\"";
    }
}
