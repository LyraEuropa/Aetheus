// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Shared.Components.Pipelines;

/// <summary>A cron expression read as a named frequency. <see cref="Hour"/> and <see cref="Minute"/>
/// are set whenever the expression is a single time of day at second zero, also for
/// <see cref="ScheduleFrequency.Custom"/>, so the block stays movable in time.</summary>
public sealed record ScheduleFrequencySpec(ScheduleFrequency Frequency, int? Day, int? Hour, int? Minute);

/// <summary>
/// Pure conversion between the six-field cron expression of a pipeline (seconds first) and the
/// planner's vocabulary. Only the exact shapes the planner writes are named (R-41: an increasing list of two or more
/// days of the week, and a day-of-month step <c>1-31/N</c>); anything else (other lists, intervals, ranges other than
/// 1-5, non-zero seconds, a month field) is
/// <see cref="ScheduleFrequency.Custom"/>, never approximated to a named frequency.
/// </summary>
public static class ScheduleFrequencyCodec
{
    public const int MaxMonthDay = 28;

    /// <summary>R-41: the shortest and longest interval of <see cref="ScheduleFrequency.EveryNDays"/> (two days is
    /// <see cref="ScheduleFrequency.EveryTwoDays"/>).</summary>
    public const int MinIntervalDays = 3;
    public const int MaxIntervalDays = 14;

    private const string EveryTwoDaysDayField = "1-31/2";
    private const string EveryNDaysPrefix = "1-31/";
    private const string WeekdaysDayOfWeekField = "1-5";
    private const int AllWeekdaysMask = 0b111_1111;

    /// <summary>R-41: the mask of days of the week (bit 0 for Sunday, 6 for Saturday) of <paramref name="days"/>;
    /// a day out of 0 to 6 is ignored.</summary>
    public static int WeekdayMask(IEnumerable<int> days) =>
        days.Where(day => day is >= 0 and <= 6).Aggregate(0, (mask, day) => mask | (1 << day));

    /// <summary>R-41: the days of the week of <paramref name="mask"/>, Sunday (0) first.</summary>
    public static IReadOnlyList<int> WeekdaysOf(int mask) =>
        [.. Enumerable.Range(0, 7).Where(day => (mask & (1 << day)) != 0)];

    /// <summary>R-41: the mask moved by <paramref name="days"/> days (a run that falls on the day before or after once
    /// converted between clocks): Saturday plus one is Sunday.</summary>
    public static int ShiftWeekdayMask(int mask, int days)
    {
        var shift = ((days % 7) + 7) % 7;
        var masked = mask & AllWeekdaysMask;
        return ((masked << shift) | (masked >> (7 - shift))) & AllWeekdaysMask;
    }

    public static ScheduleFrequencySpec Decode(string? cron)
    {
        var fields = (cron ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 6)
        {
            return Custom(null, null);
        }

        var (second, dom, month, dow) = (fields[0], fields[3], fields[4], fields[5]);
        var minute = ParseNumber(fields[1], 59);
        var hour = ParseNumber(fields[2], 23);
        if (second != "0" || minute is null || hour is null)
        {
            return Custom(null, null);
        }

        return month != "*" ? Custom(hour, minute) : DecodeDays(dom, dow, hour.Value, minute.Value);
    }

    private static ScheduleFrequencySpec DecodeDays(string dom, string dow, int hour, int minute)
    {
        var fixedShape = (dom, dow) switch
        {
            ("*", "*") => ScheduleFrequency.EveryEvening,
            ("*", WeekdaysDayOfWeekField) => ScheduleFrequency.Weekdays,
            (EveryTwoDaysDayField, "*") => ScheduleFrequency.EveryTwoDays,
            _ => ScheduleFrequency.Custom
        };

        return fixedShape != ScheduleFrequency.Custom
            ? new(fixedShape, null, hour, minute)
            : DecodeNumberedDay(dom, dow, hour, minute);
    }

    private static ScheduleFrequencySpec DecodeNumberedDay(string dom, string dow, int hour, int minute)
    {
        if (dom == "*" && ParseNumber(dow, 6) is { } weekday)
        {
            return new(ScheduleFrequency.Weekly, weekday, hour, minute);
        }

        if (dow == "*" && ParseNumber(dom, MaxMonthDay) is { } monthDay and >= 1)
        {
            return new(ScheduleFrequency.Monthly, monthDay, hour, minute);
        }

        if (dow == "*" && dom.StartsWith(EveryNDaysPrefix, StringComparison.Ordinal)
            && ParseNumber(dom[EveryNDaysPrefix.Length..], MaxIntervalDays) is { } interval and >= MinIntervalDays
            && dom == EveryNDaysPrefix + interval.ToString(CultureInfo.InvariantCulture))
        {
            return new(ScheduleFrequency.EveryNDays, interval, hour, minute);
        }

        return dom == "*" && ChosenWeekdaysMask(dow) is { } mask ? new(ScheduleFrequency.ChosenWeekdays, mask, hour, minute) : Custom(hour, minute);
    }

    /// <summary>The mask of a list of two or more distinct days written 0 to 6 in increasing order, the exact shape
    /// <see cref="Encode"/> writes; null for anything else (a range, a name, 7, a repeated or unordered day).</summary>
    private static int? ChosenWeekdaysMask(string dow)
    {
        var parts = dow.Split(',');
        if (parts.Length < 2 || parts.Any(part => part.Length != 1 || part[0] is < '0' or > '6'))
        {
            return null;
        }

        var days = parts.Select(part => part[0] - '0').ToList();
        return days.Zip(days.Skip(1)).All(pair => pair.First < pair.Second) ? WeekdayMask(days) : null;
    }

    private static string? ChosenWeekdaysField(int? mask) =>
        mask is { } value && (value & ~AllWeekdaysMask) == 0 && WeekdaysOf(value) is { Count: >= 2 } days
            ? string.Join(',', days)
            : null;

    /// <summary>The cron expression for a named frequency, or null when the spec cannot be written:
    /// <see cref="ScheduleFrequency.Custom"/>, a time out of range, or a missing or out-of-range day.</summary>
    public static string? Encode(ScheduleFrequencySpec spec)
    {
        if (spec.Hour is not (>= 0 and <= 23) || spec.Minute is not (>= 0 and <= 59))
        {
            return null;
        }

        var time = $"0 {spec.Minute} {spec.Hour}";
        return spec.Frequency switch
        {
            ScheduleFrequency.EveryEvening => $"{time} * * *",
            ScheduleFrequency.Weekdays => $"{time} * * {WeekdaysDayOfWeekField}",
            ScheduleFrequency.EveryTwoDays => $"{time} {EveryTwoDaysDayField} * *",
            ScheduleFrequency.Weekly when spec.Day is >= 0 and <= 6 => $"{time} * * {spec.Day}",
            ScheduleFrequency.Monthly when spec.Day is >= 1 and <= MaxMonthDay => $"{time} {spec.Day} * *",
            ScheduleFrequency.EveryNDays when spec.Day is >= MinIntervalDays and <= MaxIntervalDays => $"{time} {EveryNDaysPrefix}{spec.Day} * *",
            ScheduleFrequency.ChosenWeekdays when ChosenWeekdaysField(spec.Day) is { } days => $"{time} * * {days}",
            _ => null
        };
    }

    private static ScheduleFrequencySpec Custom(int? hour, int? minute) => new(ScheduleFrequency.Custom, null, hour, minute);

    private static int? ParseNumber(string field, int max)
    {
        if (field.Length is 0 or > 2 || !field.All(char.IsAsciiDigit))
        {
            return null;
        }

        var value = int.Parse(field, CultureInfo.InvariantCulture);
        return value <= max ? value : null;
    }
}
