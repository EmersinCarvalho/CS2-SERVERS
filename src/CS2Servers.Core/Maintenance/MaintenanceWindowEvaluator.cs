namespace CS2Servers.Core.Maintenance;

public sealed record MaintenanceWindowEvaluation(
    bool IsWithinWindow,
    DateTimeOffset LocalTime,
    string ResolvedTimeZoneId,
    string? DeferReason);

public static class MaintenanceWindowEvaluator
{
    public static TimeZoneInfo ResolveTimeZone(string? timeZoneId)
    {
        if (!string.IsNullOrWhiteSpace(timeZoneId))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId.Trim()); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.Local;
    }

    public static MaintenanceWindowEvaluation EvaluateWindow(DateTimeOffset utcNow, MaintenancePolicy policy)
    {
        var tz = ResolveTimeZone(policy.TimeZoneId);
        var local = TimeZoneInfo.ConvertTime(utcNow, tz);
        var timeOfDay = TimeOnly.FromDateTime(local.DateTime);

        bool hasWindow = policy.WindowStartLocal is TimeOnly wStart && policy.WindowEndLocal is TimeOnly wEnd;
        bool crossesMidnight = hasWindow && policy.WindowStartLocal!.Value > policy.WindowEndLocal!.Value;

        if (hasWindow)
        {
            TimeOnly start = policy.WindowStartLocal!.Value;
            TimeOnly end = policy.WindowEndLocal!.Value;
            bool inRange = crossesMidnight
                ? (timeOfDay >= start || timeOfDay <= end)
                : (timeOfDay >= start && timeOfDay <= end);

            if (!inRange)
            {
                return new MaintenanceWindowEvaluation(
                    false,
                    local,
                    tz.Id,
                    $"Fora da janela horária de manutenção ({start:HH\\:mm}–{end:HH\\:mm} {tz.Id}).");
            }
        }

        if (policy.AllowedDaysOfWeek is { Count: > 0 })
        {
            // When inside the post-midnight portion of a cross-midnight window (e.g. 23:00-05:00 at 02:15),
            // ownership belongs to the day on which the maintenance window started.
            var effectiveDay = crossesMidnight && timeOfDay <= policy.WindowEndLocal!.Value
                ? local.AddDays(-1).DayOfWeek
                : local.DayOfWeek;

            if (!policy.AllowedDaysOfWeek.Contains(effectiveDay))
            {
                return new MaintenanceWindowEvaluation(
                    false,
                    local,
                    tz.Id,
                    $"Fora dos dias permitidos de manutenção ({effectiveDay} em {tz.Id}).");
            }
        }

        return new MaintenanceWindowEvaluation(true, local, tz.Id, null);
    }

    public static DateTimeOffset? ComputeNextWindowStartUtc(DateTimeOffset utcNow, MaintenancePolicy policy)
    {
        var tz = ResolveTimeZone(policy.TimeZoneId);
        var eval = EvaluateWindow(utcNow, policy);
        if (eval.IsWithinWindow)
            return utcNow;

        TimeOnly start = policy.WindowStartLocal ?? new TimeOnly(0, 0);
        var localNow = eval.LocalTime;

        for (int dayOffset = 0; dayOffset <= 8; dayOffset++)
        {
            DateOnly candidateDate = DateOnly.FromDateTime(localNow.DateTime).AddDays(dayOffset);
            if (policy.AllowedDaysOfWeek is { Count: > 0 } && !policy.AllowedDaysOfWeek.Contains(candidateDate.DayOfWeek))
                continue;

            DateTime naiveLocal = candidateDate.ToDateTime(start);
            if (tz.IsInvalidTime(naiveLocal))
                naiveLocal = naiveLocal.AddHours(1);

            TimeSpan offset = tz.IsAmbiguousTime(naiveLocal)
                ? tz.GetAmbiguousTimeOffsets(naiveLocal)[0]
                : tz.GetUtcOffset(naiveLocal);

            var candidateDto = new DateTimeOffset(naiveLocal, offset);
            var candidateUtc = candidateDto.ToUniversalTime();
            if (candidateUtc > utcNow)
                return candidateUtc;
        }

        return null;
    }
}
