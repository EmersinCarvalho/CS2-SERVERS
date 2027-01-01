using System.Text;
using CS2Servers.Contracts;

namespace CS2Servers.Core.Integrations;

public sealed record SiteSyncHistoryDisplayItem(
    string Action,
    string Summary,
    DateTimeOffset LatestTimestampUtc,
    DateTimeOffset EarliestTimestampUtc,
    bool Succeeded,
    bool IsWarning,
    int GroupedCount,
    int? StatusCode);

/// <summary>
/// Compacts consecutive routine successful heartbeats for compact display without
/// hiding failures, pauses, resumes, configuration/state changes, manual actions,
/// or discarding any persisted raw history records.
/// </summary>
public static class SiteSyncHistorySummarizer
{
    public const int DefaultCompactMaxItems = 5;

    public static bool IsGroupableRoutineHeartbeat(SiteSyncHistoryEntryDto entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Succeeded
            && entry.RejectedCount == 0
            && entry.StaleCount == 0
            && string.Equals(entry.Action, "Heartbeat", StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<SiteSyncHistoryDisplayItem> Summarize(
        IReadOnlyList<SiteSyncHistoryEntryDto> entries,
        int? maxItems = null,
        TimeZoneInfo? displayTimeZone = null)
    {
        if (entries is null || entries.Count == 0)
            return [];

        if (maxItems.HasValue && maxItems.Value <= 0)
            return [];

        var tz = displayTimeZone ?? TimeZoneInfo.Local;
        var result = new List<SiteSyncHistoryDisplayItem>(
            maxItems.HasValue ? Math.Min(maxItems.Value, entries.Count) : Math.Min(entries.Count, 32));

        int i = 0;
        while (i < entries.Count)
        {
            var current = entries[i];
            if (IsGroupableRoutineHeartbeat(current))
            {
                int count = 1;
                var latestUtc = current.TimestampUtc;
                var earliestUtc = current.TimestampUtc;
                int? statusCode = current.StatusCode;
                i++;

                while (i < entries.Count && IsGroupableRoutineHeartbeat(entries[i]))
                {
                    var next = entries[i];
                    if (next.TimestampUtc > latestUtc) latestUtc = next.TimestampUtc;
                    if (next.TimestampUtc < earliestUtc) earliestUtc = next.TimestampUtc;
                    count++;
                    i++;
                }

                string localTime = TimeZoneInfo.ConvertTime(latestUtc, tz).ToString("HH:mm");
                string summary = count == 1
                    ? $"Sincronização normal · 1 envio bem-sucedido · última às {localTime}"
                    : $"Sincronização normal · {count} envios bem-sucedidos · última às {localTime}";

                result.Add(new SiteSyncHistoryDisplayItem(
                    Action: "Heartbeat",
                    Summary: summary,
                    LatestTimestampUtc: latestUtc,
                    EarliestTimestampUtc: earliestUtc,
                    Succeeded: true,
                    IsWarning: false,
                    GroupedCount: count,
                    StatusCode: statusCode));
            }
            else
            {
                bool isWarning = current.Succeeded && (current.RejectedCount > 0 || current.StaleCount > 0);
                result.Add(new SiteSyncHistoryDisplayItem(
                    Action: current.Action,
                    Summary: current.Summary,
                    LatestTimestampUtc: current.TimestampUtc,
                    EarliestTimestampUtc: current.TimestampUtc,
                    Succeeded: current.Succeeded,
                    IsWarning: isWarning,
                    GroupedCount: 1,
                    StatusCode: current.StatusCode));
                i++;
            }

            if (maxItems.HasValue && result.Count >= maxItems.Value)
                break;
        }

        return result;
    }

    public static string ComputeDisplayFingerprint(
        string? siteId,
        int totalRawCount,
        IReadOnlyList<SiteSyncHistoryDisplayItem> items)
    {
        var sb = new StringBuilder(192);
        sb.Append(siteId ?? string.Empty)
          .Append('|')
          .Append(totalRawCount)
          .Append('|')
          .Append(items.Count);

        foreach (var item in items)
        {
            sb.Append('\n')
              .Append(item.Action)
              .Append('|')
              .Append(item.Succeeded ? '1' : '0')
              .Append('|')
              .Append(item.IsWarning ? '1' : '0')
              .Append('|')
              .Append(item.GroupedCount)
              .Append('|')
              .Append(item.LatestTimestampUtc.UtcTicks)
              .Append('|')
              .Append(item.Summary);
        }

        return sb.ToString();
    }
}
