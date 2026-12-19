// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.DailyRecap;

namespace Aetheus.Back.Tests;

/// <summary>The daily recap's calendar: the previous local day across timezones and DST, and when a send is due.</summary>
public sealed class DailyRecapClockTests
{
    private static TimeZoneInfo Zone(string id)
    {
        Assert.True(DailyRecapClock.TryResolveTimeZone(id, out var zone), $"{id} is not known to this host");
        return zone;
    }

    private static DateTime Utc(int year, int month, int day, int hour, int minute = 0) =>
        new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

    [Fact]
    public void DayWindow_OfAnOrdinaryParisDay_IsTwentyFourHoursFromLocalMidnight()
    {
        var (start, end) = DailyRecapClock.DayWindowUtc(new DateOnly(2026, 10, 8), Zone("Europe/Paris"));

        Assert.Equal(Utc(2026, 10, 7, 22), start);
        Assert.Equal(Utc(2026, 10, 8, 22), end);
    }

    [Fact]
    public void DayWindow_OfTheSpringChange_LastsTwentyThreeHours()
    {
        var (start, end) = DailyRecapClock.DayWindowUtc(new DateOnly(2026, 3, 29), Zone("Europe/Paris"));

        Assert.Equal(Utc(2026, 3, 28, 23), start);
        Assert.Equal(Utc(2026, 3, 29, 22), end);
        Assert.Equal(TimeSpan.FromHours(23), end - start);
    }

    [Fact]
    public void DayWindow_OfTheAutumnChange_LastsTwentyFiveHours()
    {
        var (start, end) = DailyRecapClock.DayWindowUtc(new DateOnly(2026, 10, 25), Zone("Europe/Paris"));

        Assert.Equal(Utc(2026, 10, 24, 22), start);
        Assert.Equal(Utc(2026, 10, 25, 23), end);
        Assert.Equal(TimeSpan.FromHours(25), end - start);
    }

    [Fact]
    public void DayWindow_FollowsTheConfiguredZone_NotTheServerClock()
    {
        var (newYorkStart, _) = DailyRecapClock.DayWindowUtc(new DateOnly(2026, 10, 8), Zone("America/New_York"));
        var (utcStart, utcEnd) = DailyRecapClock.DayWindowUtc(new DateOnly(2026, 10, 8), TimeZoneInfo.Utc);

        Assert.Equal(Utc(2026, 10, 8, 4), newYorkStart);
        Assert.Equal(Utc(2026, 10, 8, 0), utcStart);
        Assert.Equal(Utc(2026, 10, 9, 0), utcEnd);
    }

    [Fact]
    public void LocalToday_TurnsAtLocalMidnight()
    {
        var paris = Zone("Europe/Paris");

        Assert.Equal(new DateOnly(2026, 10, 8), DailyRecapClock.LocalToday(Utc(2026, 10, 8, 21, 59), paris));
        Assert.Equal(new DateOnly(2026, 10, 9), DailyRecapClock.LocalToday(Utc(2026, 10, 8, 22, 0), paris));
    }

    [Fact]
    public void Decide_IsDueAtTheSendTime_AndCoversThePreviousDay()
    {
        // 05:00 UTC is 07:00 in Paris (summer time).
        var decision = DailyRecapClock.Decide(Utc(2026, 10, 9, 5), true, new TimeOnly(7, 0), Zone("Europe/Paris"), new DateOnly(2026, 10, 8));

        Assert.Equal(DailyRecapScheduleOutcome.Due, decision.Outcome);
        Assert.Equal(new DateOnly(2026, 10, 9), decision.Today);
        Assert.Equal(new DateOnly(2026, 10, 8), decision.CoveredDay);
    }

    [Fact]
    public void Decide_IsNotDueOneMinuteBefore()
    {
        var decision = DailyRecapClock.Decide(Utc(2026, 10, 9, 4, 59), true, new TimeOnly(7, 0), Zone("Europe/Paris"), null);

        Assert.Equal(DailyRecapScheduleOutcome.NotYet, decision.Outcome);
    }

    [Fact]
    public void Decide_ReadsTheSendTimeInTheConfiguredZone()
    {
        // The same instant is 07:00 in Paris but 01:00 in New York.
        var decision = DailyRecapClock.Decide(Utc(2026, 10, 9, 5), true, new TimeOnly(7, 0), Zone("America/New_York"), null);

        Assert.Equal(DailyRecapScheduleOutcome.NotYet, decision.Outcome);
    }

    [Fact]
    public void Decide_NeverSendsTheSameDayTwice()
    {
        var decision = DailyRecapClock.Decide(Utc(2026, 10, 9, 15), true, new TimeOnly(7, 0), Zone("Europe/Paris"), new DateOnly(2026, 10, 9));

        Assert.Equal(DailyRecapScheduleOutcome.AlreadySent, decision.Outcome);
    }

    [Fact]
    public void Decide_ABackendBackWithinTheWindowAfterTheSendTime_StillSendsOnce()
    {
        // The backend restarted at 07:20 and yesterday's recap was not claimed yet: it goes, once.
        var decision = DailyRecapClock.Decide(Utc(2026, 10, 9, 5, 20), true, new TimeOnly(7, 0), Zone("Europe/Paris"), new DateOnly(2026, 10, 7));

        Assert.Equal(DailyRecapScheduleOutcome.Due, decision.Outcome);
        Assert.Equal(new DateOnly(2026, 10, 8), decision.CoveredDay);
    }

    [Fact]
    public void Decide_ABackendBackAfterTheWindow_SendsNothingLate()
    {
        // R14-1: the recap leaves at 07:00 Paris and at no other hour. Back at 10:30, at 15:00 or at night, the day is skipped.
        var paris = Zone("Europe/Paris");
        foreach (var (hour, minute) in new[] { (5, 30), (8, 30), (13, 0), (21, 59) })
            Assert.Equal(DailyRecapScheduleOutcome.Missed,
                DailyRecapClock.Decide(Utc(2026, 10, 9, hour, minute), true, new TimeOnly(7, 0), paris, new DateOnly(2026, 10, 7)).Outcome);
    }

    [Fact]
    public void Decide_AFreshDatabase_SendsNothingOutsideTheWindow()
    {
        // No send date at all (new instance, restored database): 15:00 Paris is not a send hour.
        var decision = DailyRecapClock.Decide(Utc(2026, 10, 9, 13), true, new TimeOnly(7, 0), Zone("Europe/Paris"), null);

        Assert.Equal(DailyRecapScheduleOutcome.Missed, decision.Outcome);
    }

    [Fact]
    public void Decide_StaysAtSevenParisWallClock_AcrossTheDstChanges()
    {
        var paris = Zone("Europe/Paris");
        var seven = new TimeOnly(7, 0);

        // Winter (UTC+1): 07:00 Paris is 06:00 UTC; 05:00 UTC (06:00 Paris) is early, and 07:00 UTC (08:00 Paris) is late.
        Assert.Equal(DailyRecapScheduleOutcome.NotYet, DailyRecapClock.Decide(Utc(2026, 12, 14, 5), true, seven, paris, null).Outcome);
        Assert.Equal(DailyRecapScheduleOutcome.Due, DailyRecapClock.Decide(Utc(2026, 12, 14, 6), true, seven, paris, null).Outcome);
        Assert.Equal(DailyRecapScheduleOutcome.Missed, DailyRecapClock.Decide(Utc(2026, 12, 14, 7), true, seven, paris, null).Outcome);

        // Summer (UTC+2): 07:00 Paris is 05:00 UTC; 06:00 UTC is 08:00 Paris, which is late (the UTC-hour bug sent at 08:00 or 09:00).
        Assert.Equal(DailyRecapScheduleOutcome.Due, DailyRecapClock.Decide(Utc(2026, 7, 14, 5), true, seven, paris, null).Outcome);
        Assert.Equal(DailyRecapScheduleOutcome.Missed, DailyRecapClock.Decide(Utc(2026, 7, 14, 6), true, seven, paris, null).Outcome);

        // The change days themselves (29 March and 25 October 2026 at 02:00/03:00, so 07:00 is on the new offset).
        Assert.Equal(DailyRecapScheduleOutcome.Due, DailyRecapClock.Decide(Utc(2026, 3, 29, 5), true, seven, paris, null).Outcome);
        Assert.Equal(DailyRecapScheduleOutcome.Due, DailyRecapClock.Decide(Utc(2026, 10, 25, 6), true, seven, paris, null).Outcome);
    }

    [Fact]
    public void Decide_ASendTimeTheSpringJumpSkips_HappensAtTheFirstMinuteThatExists()
    {
        // 02:30 does not exist on 29 March 2026 in Paris (02:00 jumps to 03:00): it is due at 03:00 local (01:00 UTC), once.
        var paris = Zone("Europe/Paris");
        var half = new TimeOnly(2, 30);

        Assert.Equal(DailyRecapScheduleOutcome.NotYet, DailyRecapClock.Decide(Utc(2026, 3, 29, 0, 59), true, half, paris, null).Outcome);
        Assert.Equal(DailyRecapScheduleOutcome.Due, DailyRecapClock.Decide(Utc(2026, 3, 29, 1, 0), true, half, paris, null).Outcome);
    }

    [Fact]
    public void Decide_SendsNothingWhenSwitchedOff()
    {
        var decision = DailyRecapClock.Decide(Utc(2026, 10, 9, 8), false, new TimeOnly(7, 0), Zone("Europe/Paris"), null);

        Assert.Equal(DailyRecapScheduleOutcome.Disabled, decision.Outcome);
    }

    [Fact]
    public void UnknownZone_IsRefused()
    {
        Assert.False(DailyRecapClock.TryResolveTimeZone("Mars/Olympus_Mons", out _));
        Assert.False(DailyRecapClock.TryResolveTimeZone("  ", out _));
    }
}
