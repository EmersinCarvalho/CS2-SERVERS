namespace CS2Servers.Core.Automation;

public readonly record struct DueEvaluation(bool ShouldRunNow, bool WasMissed, DateTimeOffset? NextRunUtc);

public static class ScheduleCalculator
{
    public static readonly TimeSpan MissedGracePeriod = TimeSpan.FromMinutes(2);

    public static DateTimeOffset? ComputeNextRunUtc(
        AutomationTaskDefinition task,
        DateTimeOffset utcNow,
        TimeZoneInfo? timeZone = null)
    {
        if (!task.IsEnabled)
            return null;

        var tz = timeZone ?? TimeZoneInfo.Local;

        if (task.ScheduleMode == ScheduleMode.Interval)
        {
            int mins = Math.Clamp(task.IntervalMinutes, 1, 525600);
            return utcNow.AddMinutes(mins);
        }

        var timeOfDay = task.TimeOfDay ?? new TimeOnly(6, 0);
        var localNow = TimeZoneInfo.ConvertTime(utcNow, tz);

        for (int dayOffset = 0; dayOffset <= 8; dayOffset++)
        {
            DateTime localDate = localNow.Date.AddDays(dayOffset);
            if (task.DaysOfWeek.Count > 0 && !task.DaysOfWeek.Contains(localDate.DayOfWeek))
                continue;

            DateTime localTarget = DateTime.SpecifyKind(localDate + timeOfDay.ToTimeSpan(), DateTimeKind.Unspecified);

            // Handle DST spring-forward invalid wall-clock times cleanly.
            while (tz.IsInvalidTime(localTarget))
                localTarget = localTarget.AddMinutes(15);

            TimeSpan offset = tz.IsAmbiguousTime(localTarget)
                ? tz.GetAmbiguousTimeOffsets(localTarget).Max()
                : tz.GetUtcOffset(localTarget);

            var candidateUtc = new DateTimeOffset(localTarget, offset).ToUniversalTime();
            if (candidateUtc <= utcNow)
                continue;

            // Prevent running twice on the same local calendar day during DST fall-back if already ran recently.
            if (task.LastRunUtc is DateTimeOffset lastUtc)
            {
                var lastLocal = TimeZoneInfo.ConvertTime(lastUtc, tz);
                if (lastLocal.Date == localDate && Math.Abs((candidateUtc - lastUtc).TotalHours) < 2.0)
                    continue;
            }

            return candidateUtc;
        }

        return utcNow.AddDays(1);
    }

    public static DueEvaluation EvaluateDue(
        AutomationTaskDefinition task,
        DateTimeOffset utcNow,
        bool isStartupOrTimeJump,
        TimeZoneInfo? timeZone = null)
    {
        if (!task.IsEnabled)
            return new DueEvaluation(false, false, null);

        if (task.NextRunUtc is not DateTimeOffset nextUtc)
            return new DueEvaluation(false, false, ComputeNextRunUtc(task, utcNow, timeZone));

        if (utcNow < nextUtc)
        {
            // Detect backward clock jump: if NextRunUtc is unexpectedly far ahead (e.g. > 2x interval after system clock moved backwards), recompute.
            if (task.ScheduleMode == ScheduleMode.Interval)
            {
                int mins = Math.Clamp(task.IntervalMinutes, 1, 525600);
                if (nextUtc - utcNow > TimeSpan.FromMinutes(mins * 2.0))
                    return new DueEvaluation(false, false, ComputeNextRunUtc(task, utcNow, timeZone));
            }
            return new DueEvaluation(false, false, nextUtc);
        }

        bool overdueBeyondGrace = (utcNow - nextUtc) > MissedGracePeriod;
        DateTimeOffset? recomputed = ComputeNextRunUtc(task, utcNow, timeZone);

        if (overdueBeyondGrace || isStartupOrTimeJump && (utcNow - nextUtc) > TimeSpan.FromSeconds(30))
        {
            return task.MissedPolicy == MissedTaskPolicy.RunOnceOnStartup
                ? new DueEvaluation(true, true, recomputed)
                : new DueEvaluation(false, true, recomputed);
        }

        return new DueEvaluation(true, false, recomputed);
    }
}
