using System.Collections.Concurrent;
using System.Globalization;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Maintenance;

public sealed record PlayerWarningSendRecord(
    string OperationId,
    string InstanceId,
    int MilestoneSeconds,
    string SanitizedMessage,
    DateTimeOffset SentAtUtc);

public sealed class MaintenancePlayerWarningCoordinator
{
    public static readonly int[] DefaultMilestonesSeconds = [600, 300, 60, 30];
    public const string DefaultTemplate = "Manutencao programada ({motivo}) em {tempo} no servidor {servidor}.";

    private readonly RconService? rconService;
    private readonly TimeProvider timeProvider;
    private readonly ConcurrentDictionary<string, HashSet<string>> sentKeysByOperation = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> targetTimesByOperation = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> cancelledOperations = new(StringComparer.Ordinal);
    private readonly List<PlayerWarningSendRecord> recentSends = [];
    private readonly object sync = new();

    public MaintenancePlayerWarningCoordinator(RconService? rconService = null, TimeProvider? timeProvider = null)
    {
        this.rconService = rconService;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public IReadOnlyList<PlayerWarningSendRecord> GetRecentSendsSnapshot()
    {
        lock (sync) return recentSends.ToArray();
    }

    public void CancelPendingWarnings(string operationId)
    {
        if (string.IsNullOrWhiteSpace(operationId)) return;
        cancelledOperations[operationId] = 1;
        targetTimesByOperation.TryRemove(operationId, out _);
        sentKeysByOperation.TryRemove(operationId, out _);
    }

    public void RescheduleOnDefer(string operationId, DateTimeOffset newScheduledStopUtc)
    {
        if (string.IsNullOrWhiteSpace(operationId)) return;
        targetTimesByOperation[operationId] = newScheduledStopUtc;
        // Allow previously unreached milestones to fire on the new deferred timeline without re-firing already-sent identical milestones
        var remaining = Math.Max(0, (int)Math.Ceiling((newScheduledStopUtc - timeProvider.GetUtcNow()).TotalSeconds));
        lock (sync)
        {
            if (sentKeysByOperation.TryGetValue(operationId, out var sent))
            {
                // Keep milestones already delivered within the past window only if we haven't pushed past them; clear larger milestones that are now back in the future
                var toRemove = sent.Where(k =>
                {
                    int sep = k.LastIndexOf(':');
                    return sep > 0 && int.TryParse(k[(sep + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) && m < remaining;
                }).ToArray();
                foreach (string r in toRemove)
                    sent.Remove(r);
            }
        }
    }

    public async Task<IReadOnlyList<PlayerWarningSendRecord>> DispatchDueWarningsAsync(
        string operationId,
        string reason,
        IReadOnlyList<InstanceLaunchProfile> activeTargets,
        DateTimeOffset scheduledStopUtc,
        MaintenancePolicy policy,
        CancellationToken token = default)
    {
        if (cancelledOperations.ContainsKey(operationId))
            return [];

        if (rconService is null || activeTargets.Count == 0 || !targetTimesByOperation.TryAdd(operationId, scheduledStopUtc))
        {
            if (targetTimesByOperation.ContainsKey(operationId))
                targetTimesByOperation[operationId] = scheduledStopUtc;
            if (rconService is null || activeTargets.Count == 0)
                return [];
        }

        int[] schedule = NormalizeSchedule(policy.WarningScheduleSeconds);
        if (schedule.Length == 0)
            return [];

        DateTimeOffset now = timeProvider.GetUtcNow();
        int remainingSec = Math.Max(0, (int)Math.Ceiling((scheduledStopUtc - now).TotalSeconds));
        string template = string.IsNullOrWhiteSpace(policy.WarningMessageTemplate)
            ? DefaultTemplate
            : policy.WarningMessageTemplate!;

        var dispatched = new List<PlayerWarningSendRecord>();
        // Choose the tightest milestone currently reached (e.g. remaining=300s -> 300s, superseding 600s) so players never receive stacked stale warnings
        int? tightestDue = schedule
            .Where(m => remainingSec <= m)
            .OrderBy(m => m)
            .Cast<int?>()
            .FirstOrDefault();

        if (tightestDue is not int milestone)
            return dispatched;

        foreach (var target in activeTargets)
        {
            string dedupKey = $"{target.Instance.Id}:{milestone}";
            bool alreadySent;
            lock (sync)
            {
                var set = sentKeysByOperation.GetOrAdd(operationId, _ => new HashSet<string>(StringComparer.Ordinal));
                alreadySent = !set.Add(dedupKey);
                foreach (int looser in schedule.Where(m => m > milestone))
                    set.Add($"{target.Instance.Id}:{looser}");
            }

            if (alreadySent)
                continue;

            if (!targetTimesByOperation.ContainsKey(operationId))
                break;

            string formatted = FormatSafeMessage(template, reason, milestone, target.Instance.Name);
            string cmd = RconCommandBuilder.BuildSay(formatted);
            try
            {
                await rconService.SendCommandAsync(target.Instance.Id, target.Instance.Port, cmd, token).ConfigureAwait(false);
                var rec = new PlayerWarningSendRecord(operationId, target.Instance.Id, milestone, formatted, timeProvider.GetUtcNow());
                lock (sync)
                {
                    recentSends.Add(rec);
                    if (recentSends.Count > 200)
                        recentSends.RemoveAt(0);
                }
                dispatched.Add(rec);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch
            {
                // Do not fail coordinated maintenance solely because an optional chat broadcast failed
            }
        }

        return dispatched;
    }

    public static string FormatSafeMessage(string template, string reason, int remainingSeconds, string serverName)
    {
        string timeText = remainingSeconds >= 60
            ? $"{Math.Max(1, (int)Math.Round(remainingSeconds / 60.0))} min"
            : $"{Math.Max(0, remainingSeconds)} s";

        string raw = (string.IsNullOrWhiteSpace(template) ? DefaultTemplate : template)
            .Replace("{motivo}", SanitizeFragment(reason), StringComparison.OrdinalIgnoreCase)
            .Replace("{tempo}", SanitizeFragment(timeText), StringComparison.OrdinalIgnoreCase)
            .Replace("{servidor}", SanitizeFragment(serverName), StringComparison.OrdinalIgnoreCase);

        string cleaned = SanitizeFragment(raw);
        if (cleaned.Length == 0)
            cleaned = $"Manutencao em {timeText}";
        if (cleaned.Length > 190)
            cleaned = cleaned[..190];
        return cleaned;
    }

    private static string SanitizeFragment(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        Span<char> buf = stackalloc char[Math.Min(text.Length, 256)];
        int pos = 0;
        foreach (char c in text)
        {
            if (pos >= buf.Length) break;
            if (c is ';' or '\r' or '\n' or '\0' or '"' or '|' or '\\')
                buf[pos++] = ' ';
            else if (!char.IsControl(c))
                buf[pos++] = c;
        }
        return new string(buf[..pos]).Trim();
    }

    private static int[] NormalizeSchedule(IReadOnlyList<int>? schedule)
    {
        if (schedule is null)
            return DefaultMilestonesSeconds;
        return schedule
            .Where(s => s is 600 or 300 or 60 or 30 || (s > 0 && s <= 3600))
            .Distinct()
            .OrderByDescending(s => s)
            .ToArray();
    }
}
