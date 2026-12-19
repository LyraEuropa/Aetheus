// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.DailyRecap;

/// <summary>
/// The calendar arithmetic of the recap, kept pure so it can be tested across timezones and DST
/// changes: which local day it is, the UTC bounds of a local day, and whether a send is due.
/// </summary>
internal static class DailyRecapClock
{
    public static bool TryResolveTimeZone(string? id, out TimeZoneInfo timeZone)
    {
        timeZone = TimeZoneInfo.Utc;
        if (string.IsNullOrWhiteSpace(id)) return false;
        return TimeZoneInfo.TryFindSystemTimeZoneById(id.Trim(), out timeZone!);
    }

    public static DateOnly LocalToday(DateTime utcNow, TimeZoneInfo timeZone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(AsUtc(utcNow), timeZone));

    /// <summary>
    /// The UTC instants where the local day starts and the next one starts. A day around a DST change
    /// lasts 23 or 25 hours; a midnight that the change skips starts the day at the first valid minute.
    /// </summary>
    public static (DateTime StartUtc, DateTime EndUtc) DayWindowUtc(DateOnly day, TimeZoneInfo timeZone) =>
        (LocalMidnightToUtc(day, timeZone), LocalMidnightToUtc(day.AddDays(1), timeZone));

    /// <summary>
    /// How long after the send time a daily mail may still leave (user decision 2026-12-14, R14-1: the recap mails
    /// leave at the send time, 07:00 Europe/Paris, and at no other hour). It absorbs a restart or a leader change
    /// at the send time; a backend that comes back later skips that day instead of sending at 10:30, 15:00 or night.
    /// </summary>
    public static readonly TimeSpan SendWindow = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Whether the mail of the local day is due: only from the send time of the local day (in the zone, so DST
    /// never moves it off 07:00 wall-clock) to <see cref="SendWindow"/> after it, and only once per day.
    /// </summary>
    public static DailyRecapScheduleDecision Decide(
        DateTime utcNow, bool enabled, TimeOnly sendTime, TimeZoneInfo timeZone, DateOnly? lastSentDate)
    {
        var now = AsUtc(utcNow);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, timeZone));
        if (!enabled) return new(DailyRecapScheduleOutcome.Disabled, today);
        if (lastSentDate is { } last && last >= today) return new(DailyRecapScheduleOutcome.AlreadySent, today);
        var dueUtc = LocalToUtc(today, sendTime, timeZone);
        if (now < dueUtc) return new(DailyRecapScheduleOutcome.NotYet, today);
        return now < dueUtc + SendWindow
            ? new(DailyRecapScheduleOutcome.Due, today)
            : new(DailyRecapScheduleOutcome.Missed, today);
    }

    private static DateTime LocalMidnightToUtc(DateOnly day, TimeZoneInfo timeZone) =>
        LocalToUtc(day, TimeOnly.MinValue, timeZone);

    private static DateTime LocalToUtc(DateOnly day, TimeOnly time, TimeZoneInfo timeZone)
    {
        var local = day.ToDateTime(time, DateTimeKind.Unspecified);
        // A wall-clock time the DST jump skips (a zone with no 00:00, or a 02:30 in spring) happens at the first minute that exists.
        while (timeZone.IsInvalidTime(local)) local = local.AddMinutes(1);
        return TimeZoneInfo.ConvertTimeToUtc(local, timeZone);
    }

    private static DateTime AsUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
