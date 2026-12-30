// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Front.Components.Pipelines;

/// <summary>The sentences of the build planner: a frequency in words, a duration, a time. A frequency is
/// never shown as its enum name or its cron expression (except a custom one, shown as written because it
/// has no words), and every text goes through the localizer.</summary>
internal static class SchedulePhrases
{
    /// <summary>"Every evening at 01:00", "Once a week, on Monday, at 02:00"... for a local time and day.</summary>
    public static string Frequency(IStringLocalizer<AppStrings> localizer, ScheduleFrequency frequency, int? localDay, TimeOnly time)
    {
        var at = Time(time);
        return frequency switch
        {
            ScheduleFrequency.EveryEvening => string.Format(localizer["ScheduleEveryEvening"].Value, at),
            ScheduleFrequency.Weekdays => string.Format(localizer["ScheduleWeekdays"].Value, at),
            ScheduleFrequency.EveryTwoDays => string.Format(localizer["ScheduleEveryTwoDays"].Value, at),
            ScheduleFrequency.Weekly => string.Format(localizer["ScheduleWeekly"].Value, DayName(localDay ?? 0), at),
            ScheduleFrequency.Monthly => string.Format(localizer["ScheduleMonthly"].Value, localDay ?? 1, at),
            ScheduleFrequency.ChosenWeekdays => string.Format(localizer["ScheduleChosenWeekdays"].Value, DayNames(localDay ?? 0), at),
            ScheduleFrequency.EveryNDays => string.Format(localizer["ScheduleEveryNDays"].Value, localDay ?? ScheduleFrequencyCodec.MinIntervalDays, at),
            _ => localizer["ScheduleCustom"].Value
        };
    }

    /// <summary>R-41: "Monday, Wednesday, Friday": the days of a mask (bit 0 for Sunday), Monday first.</summary>
    public static string DayNames(int mask) =>
        string.Join(", ", ScheduleFrequencyCodec.WeekdaysOf(mask).OrderBy(day => (day + 6) % 7).Select(DayName));

    /// <summary>The frequency of a task at the reader's clock; a custom expression is its own text.</summary>
    public static string Frequency(IStringLocalizer<AppStrings> localizer, ScheduledTaskDto task, LocalSchedule? local) =>
        task.AfterPipelineName is not null ? After(localizer, task)
        : task.Frequency == ScheduleFrequency.Custom || local is null
            ? localizer["ScheduleCustom"].Value
            : Frequency(localizer, task.Frequency, local.Value.Day, local.Value.Time);

    /// <summary>Recette R-40: "After {pipeline}" for a pipeline started after another one, with "after a success only" when it
    /// waits for a successful run; empty for a pipeline started at a fixed time. D21-29: followed by "at the latest at 06:30
    /// (Europe/Paris)" when its start is bounded.</summary>
    public static string After(IStringLocalizer<AppStrings> localizer, ScheduledTaskDto task)
    {
        if (task.AfterPipelineName is not { } upstream) return string.Empty;
        var after = string.Format(localizer[task.AfterSuccessOnly ? "ScheduleAfterSuccess" : "ScheduleAfterAny"].Value, upstream);
        return task.AfterNotAfter is { Length: > 0 } notAfter
            ? string.Format(localizer["ScheduleAfterNotAfter"].Value, after, notAfter, task.AfterTimeZone ?? "UTC")
            : after;
    }

    /// <summary>How many of the skipped nights are named; the rest are counted.</summary>
    private const int NamedExclusions = 3;

    /// <summary>D21-29: why a chained pipeline will not start on the nights its window excludes, at the clock of that window;
    /// null when none is excluded. A night already past is not announced: the plan also covers the days before today.</summary>
    public static string? Excluded(IStringLocalizer<AppStrings> localizer, ScheduledTaskDto task, DateTime nowUtc)
    {
        var excluded = task.ExcludedStartsUtc.ConvertAll(Utc).FindAll(start => start > nowUtc);
        if (excluded.Count == 0 || task.AfterPipelineName is not { } upstream) return null;
        var zoneName = task.AfterTimeZone ?? "UTC";
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(zoneName, out var zone)) (zone, zoneName) = (TimeZoneInfo.Utc, "UTC");
        var nights = string.Join(", ", excluded.Take(NamedExclusions).Select(start => ExcludedNight(start, zone)));
        if (excluded.Count > NamedExclusions)
            nights += string.Create(CultureInfo.InvariantCulture, $" (+{excluded.Count - NamedExclusions})");
        return string.Format(localizer["ScheduleAfterExcluded"].Value, nights, upstream, task.AfterNotAfter, task.AfterTimeZone ?? "UTC");
    }

    // The API client hands the times over in the browser's local time (UtcToLocalDateTimeConverter).
    private static DateTime Utc(DateTime start) =>
        start.Kind == DateTimeKind.Local ? start.ToUniversalTime() : System.DateTime.SpecifyKind(start, DateTimeKind.Utc);

    private static string ExcludedNight(DateTime startUtc, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTimeFromUtc(startUtc, zone).ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);

    /// <summary>"i.e. 00:00 UTC": what the engine reads, shown beside the local time.</summary>
    public static string Utc(IStringLocalizer<AppStrings> localizer, ScheduledTaskDto task) =>
        task.Hour is { } hour && task.Minute is { } minute
            ? string.Format(localizer["ScheduleUtcSecondary"].Value, Time(new TimeOnly(hour, minute)))
            : string.Empty;

    /// <summary>The duration of a server action: planned, or the one of its latest successful run.</summary>
    public static string Duration(IStringLocalizer<AppStrings> localizer, ScheduledTaskDto task) =>
        string.Format(localizer[task.IsPlanned ? "ScheduleDurationPlanned" : "ScheduleDurationLastSuccess"].Value, Minutes(PlannedMinutes(task)));

    /// <summary>Where a task's duration comes from. The planned flag wins, and a task that is not planned without a source of
    /// its own (a server action) takes the one of its latest successful run.</summary>
    public static ScheduleDurationSource SourceOf(ScheduledTaskDto task) =>
        task.IsPlanned ? ScheduleDurationSource.Planned
        : task.DurationSource == ScheduleDurationSource.LastRun ? ScheduleDurationSource.LastRun
        : ScheduleDurationSource.LastSuccess;

    /// <summary>R-58 and the user decision of 2026-11-25: a pipeline always shows a time. The one of its latest successful run (no average, user decision 2026-11-27);
    /// with none, the duration of its latest completed run, the reason said; the planned default only when no run ever
    /// completed.</summary>
    public static string PipelineDuration(IStringLocalizer<AppStrings> localizer, ScheduledTaskDto task) =>
        string.Format(localizer[SourceOf(task) switch
        {
            ScheduleDurationSource.Planned => "ScheduleDurationNeverCompleted",
            ScheduleDurationSource.LastRun => "ScheduleDurationLastRun",
            _ => "ScheduleDurationLastSuccess"
        }].Value, Minutes(PlannedMinutes(task)));

    /// <summary>The minutes the planner uses for a task, never under <see cref="ScheduleDefaults.MinimumMinutes"/>.</summary>
    public static int PlannedMinutes(ScheduledTaskDto task) => ScheduleDefaults.AtLeastMinimum(task.DurationMinutes);

    /// <summary>The visible text of a block of the calendar: its name and its duration, "aetheus-demo · 22 min". LyraScheduler
    /// writes only the title in a block of the time grid, so the duration is part of it.</summary>
    public static string BlockLabel(string name, ScheduledTaskDto task) => $"{name} · {Minutes(PlannedMinutes(task))}";

    /// <summary>The time of a completed latest run: its real execution time, and the time it waited beside it when it did.</summary>
    public static string LastRunDuration(IStringLocalizer<AppStrings> localizer, ScheduleLastRunDto run) =>
        run.DurationMinutes is not { } minutes ? string.Empty
        : run.QueuedMinutes is { } queued ? string.Format(localizer["ScheduleLastRunQueued"].Value, Minutes(minutes), Minutes(queued))
        : Minutes(minutes);

    /// <summary>"1 h", "1 h 12", "24 min".</summary>
    public static string Minutes(int minutes)
    {
        var hours = minutes / 60;
        var rest = minutes % 60;
        if (hours == 0) return string.Create(CultureInfo.CurrentCulture, $"{rest} min");
        return rest == 0
            ? string.Create(CultureInfo.CurrentCulture, $"{hours} h")
            : string.Create(CultureInfo.CurrentCulture, $"{hours} h {rest:D2}");
    }

    public static string Time(TimeOnly time) => time.ToString("t", CultureInfo.CurrentCulture);

    public static string DayName(int dayOfWeek) =>
        CultureInfo.CurrentCulture.DateTimeFormat.GetDayName((DayOfWeek)(((dayOfWeek % 7) + 7) % 7));

    /// <summary>The short date and time of an instant, at the reader's clock.</summary>
    public static string DateTime(DateTime utc, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTimeFromUtc(System.DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone)
            .ToString("g", CultureInfo.CurrentCulture);
}
