// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text.Json;
using Aetheus.Back.Components.DailyRecap;
using Aetheus.Back.Data;
using Aetheus.Shared.Components.Notifications;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// The daily CVE mail of the vulnerability watch on PostgreSQL (recette R-25 and R-26, decisions of 2026-11-03): once a day,
/// at the daily recap's own hour (07:00 Paris by default, and at no other hour), ONE event for all the projects listing what no mail has told yet
/// (the Medium and Low ones, user decision 2026-12-14) and the grave ones the immediate mail told since the last daily mail, marked as already
/// sent; nothing new, no mail (what stays open is the recap's job). Real matching, publication, digest, schedule and settings rows; the
/// clock is moved by hand; only the delivery of the event is recorded instead of made, so the recipients, the SMTP
/// delivery and the inbox are not proved here (the narrowing per recipient is proved in <c>UserNotificationDigestTests</c>).
/// The clock starts at 09:00 in Paris (2026-11-01 08:00 UTC, winter time).
/// </summary>
public sealed class CveWatchNightlyMailIntegrationTests(PostgresFixture fixture) : CveWatchTestBase(fixture)
{
    private List<JsonElement> Events() =>
        [.. Sent.Where(sent => sent.EventType == NotificationEventTypes.CveDetected).Select(sent => JsonDocument.Parse(sent.Json).RootElement.Clone())];

    private static IEnumerable<JsonElement> Vulnerabilities(JsonElement payload) =>
        payload.GetProperty("Projects").EnumerateArray().SelectMany(project => project.GetProperty("Vulnerabilities").EnumerateArray());

    private static string[] NewOnes(JsonElement payload) =>
        [.. Vulnerabilities(payload).Where(item => item.GetProperty("IsNew").GetBoolean()).Select(item => item.GetProperty("PackageName").GetString()!)];

    [Fact]
    public async Task AMediumOne_IsToldAtTheRecapHourItself_OnceADay_ThenNeverMailedAgainWhileNothingIsNew()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        await AddItemAsync(owner, "lib", "1.0.0");
        await ApplyAsync(Advisory("GHSA-1", "Lib", UpToFix, severity: "MODERATE"));
        await SetRecapHourAsync("10:00");
        await PassAsync();

        // 09:00 in Paris: the Medium did not leave with the pass, and the recap's hour has not come.
        Assert.Empty(Events());
        Assert.Equal(DailyRecapScheduleOutcome.NotYet, await NightAsync());
        Assert.Empty(Events());

        // 10:00, the recap's own hour (R14-1: no five minutes after it any more): the CVE mail leaves.
        AdvanceClock(TimeSpan.FromHours(1));
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());

        var first = Assert.Single(Events());
        Assert.True(first.GetProperty("Digest").GetBoolean());
        Assert.Equal(["lib"], NewOnes(first));
        Assert.NotNull(Assert.Single(await MatchesAsync(owner.ProjectId)).NotifiedAt);

        // The same day, however often the scheduler looks: nothing more.
        Assert.Equal(DailyRecapScheduleOutcome.AlreadySent, await NightAsync());
        Assert.Single(Events());

        // Next day: still open but nothing new, so no CVE mail at all (the daily recap says it is still open).
        AdvanceClock(TimeSpan.FromDays(1));
        await PassAsync();
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());
        Assert.Single(Events());
    }

    [Fact]
    public async Task ABackendThatIsBackLongAfterTheRecapHour_SendsNoCveMailLate_AndTheMatchesStayNewForTheNextDay()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        await AddItemAsync(owner, "lib", "1.0.0");
        await ApplyAsync(Advisory("GHSA-1", "Lib", UpToFix, severity: "MODERATE"));
        // The recap's hour is 07:00 Paris; it is 09:00 (R14-1: the mails leave at 07:00 and at no other hour).
        await SetRecapHourAsync("07:00");
        await PassAsync();

        Assert.Equal(DailyRecapScheduleOutcome.Missed, await NightAsync());

        Assert.Empty(Events());
        Assert.Null(Assert.Single(await MatchesAsync(owner.ProjectId)).NotifiedAt);

        // Tomorrow 07:00 Paris: the match is still new, it goes then.
        AdvanceClock(TimeSpan.FromHours(22));
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());
        Assert.Equal(["lib"], NewOnes(Assert.Single(Events())));
    }

    [Fact]
    public async Task TheDailyMail_ListsOnlyWhatIsNew_NotWhatWasAlreadyTold()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        await AddItemAsync(owner, "old", "1.0.0");
        await AddItemAsync(owner, "fresh", "1.0.0");
        await ApplyAsync(Advisory("GHSA-1", "Old", UpToFix, severity: "MODERATE"));
        await SetRecapHourAsync("09:00");
        await PassAsync();
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());
        Assert.Equal(["old"], NewOnes(Assert.Single(Events())));

        AdvanceClock(TimeSpan.FromDays(1));
        await ApplyAsync(Advisory("GHSA-2", "Fresh", UpToFix, severity: "MODERATE"));
        await PassAsync();
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());

        // Only the new Medium; the one told yesterday stays in the daily recap.
        var second = Events()[1];
        Assert.Equal(["fresh"], [.. Vulnerabilities(second).Select(item => item.GetProperty("PackageName").GetString()!)]);
    }

    [Fact]
    public async Task TheNightlyMail_IsOneMailForAllTheProjects_NotOnePerProject()
    {
        await ResetAndMigrateAsync();
        var alpha = await SeedProjectAsync("Alpha");
        var beta = await SeedProjectAsync("Beta");
        var gamma = await SeedProjectAsync("Gamma");
        foreach (var project in new[] { alpha, beta, gamma })
            await AddItemAsync(project, "lib", "1.0.0");
        await ApplyAsync(Advisory("GHSA-1", "Lib", UpToFix, severity: "MODERATE"));
        await SetRecapHourAsync("09:00");
        await PassAsync();

        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());

        // Three projects, one event.
        var night = Assert.Single(Events());
        Assert.Equal(
            ["Alpha", "Beta", "Gamma"],
            night.GetProperty("Projects").EnumerateArray().Select(project => project.GetProperty("ProjectName").GetString()!).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ANightThatFailsToSend_GivesTheNewMatchesBack_SoTheNextNightTellsThemAsNew()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        await AddItemAsync(owner, "lib", "1.0.0");
        await ApplyAsync(Advisory("GHSA-1", "Lib", UpToFix, severity: "MODERATE"));
        await SetRecapHourAsync("09:00");
        await PassAsync();
        FailNextSend = new InvalidOperationException("the notification service is down");

        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());

        Assert.Empty(Events());
        Assert.Null(Assert.Single(await MatchesAsync(owner.ProjectId)).NotifiedAt);

        AdvanceClock(TimeSpan.FromDays(1));
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());
        Assert.Equal(["lib"], NewOnes(Assert.Single(Events())));
    }

    [Fact]
    public async Task AGraveOneWhoseImmediateMailFailed_IsToldByTheRecap_ThenNotRecalledByTheNextOne()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        await AddItemAsync(owner, "grave", "1.0.0");
        await ApplyAsync(Advisory("GHSA-1", "Grave", UpToFix, severity: "HIGH"));
        await SetRecapHourAsync("10:00");
        FailNextSend = new InvalidOperationException("the notification service is down");
        await PassAsync(advisoriesOnly: true);
        Assert.Empty(Events());

        AdvanceClock(TimeSpan.FromHours(1));
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());
        Assert.Equal(["grave"], NewOnes(Assert.Single(Events())));

        // The recap itself told it, at the instant it records as its own: the next recap has nothing sent since, no mail.
        AdvanceClock(TimeSpan.FromDays(1));
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());
        Assert.Single(Events());
    }

    [Fact]
    public async Task AGraveOneToldByTheRecapOnARunningClock_IsNotRecalledByTheNextOne()
    {
        // On a real clock the schedule and the digest never read the same instant: the recap must claim what it tells at the
        // instant it records as its own, not at a later one, or the next recap recalls it as already sent.
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        await AddItemAsync(owner, "grave", "1.0.0");
        await ApplyAsync(Advisory("GHSA-1", "Grave", UpToFix, severity: "HIGH"));
        await SetRecapHourAsync("10:00");
        FailNextSend = new InvalidOperationException("the notification service is down");
        await PassAsync(advisoriesOnly: true);
        Assert.Empty(Events());

        AdvanceClock(TimeSpan.FromHours(1));
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightOnARunningClockAsync());
        Assert.Equal(["grave"], NewOnes(Assert.Single(Events())));

        AdvanceClock(TimeSpan.FromDays(1));
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightOnARunningClockAsync());
        Assert.Single(Events());
    }

    private static string[] AlreadySent(JsonElement payload) =>
        [.. Vulnerabilities(payload).Where(item => item.GetProperty("AlreadySent").GetBoolean()).Select(item => item.GetProperty("PackageName").GetString()!)];

    [Fact]
    public async Task AMediumAndALowOne_LeaveNoMailAtOnce_AndAreInTheNextRecapAsNew()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        await AddItemAsync(owner, "medium", "1.0.0");
        await AddItemAsync(owner, "low", "1.0.0");
        await ApplyAsync(
            Advisory("GHSA-1", "Medium", UpToFix, severity: "MODERATE", cve: "CVE-2099-0001"),
            Advisory("GHSA-2", "Low", UpToFix, severity: "LOW", cve: "CVE-2099-0002"));
        await SetRecapHourAsync("10:00");
        await PassAsync();

        Assert.Empty(Events());

        AdvanceClock(TimeSpan.FromHours(1));
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());

        var recap = Assert.Single(Events());
        Assert.True(recap.GetProperty("Digest").GetBoolean());
        Assert.Equal(["low", "medium"], NewOnes(recap).Order(StringComparer.Ordinal));
        Assert.Empty(AlreadySent(recap));
        Assert.All(await MatchesAsync(owner.ProjectId), match => Assert.NotNull(match.NotifiedAt));
    }

    [Fact]
    public async Task AGraveOneSentAtOnce_IsListedInTheNextRecap_MarkedAlreadySent_AndNotInTheOneAfter()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        await AddItemAsync(owner, "grave", "1.0.0");
        await AddItemAsync(owner, "medium", "1.0.0");
        await ApplyAsync(
            Advisory("GHSA-1", "Grave", UpToFix, severity: "HIGH", cve: "CVE-2099-0001"),
            Advisory("GHSA-2", "Medium", UpToFix, severity: "MODERATE", cve: "CVE-2099-0002"));
        await SetRecapHourAsync("10:00");
        await PassAsync();

        // The High left at once, alone.
        var immediate = Assert.Single(Events());
        Assert.False(immediate.GetProperty("Digest").GetBoolean());
        Assert.Equal(["grave"], [.. Vulnerabilities(immediate).Select(item => item.GetProperty("PackageName").GetString()!)]);

        AdvanceClock(TimeSpan.FromHours(1));
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());

        // The recap tells the Medium as new and the High again, marked as already sent (not as new).
        var recap = Events()[1];
        Assert.True(recap.GetProperty("Digest").GetBoolean());
        Assert.Equal(["medium"], NewOnes(recap));
        Assert.Equal(["grave"], AlreadySent(recap));
        Assert.Equal(1, Assert.Single(recap.GetProperty("Projects").EnumerateArray()).GetProperty("AlreadySentCount").GetInt32());

        // The next day: nothing new and nothing sent at once since the last recap, so no mail.
        AdvanceClock(TimeSpan.FromDays(1));
        await PassAsync();
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());
        Assert.Equal(2, Events().Count);
    }

    [Fact]
    public async Task AMediumOneWhosePackageMovesToAnotherAffectedVersion_IsNotToldAgain_NorRecalled()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        var item = await AddItemAsync(owner, "lib", "1.0.0");
        await ApplyAsync(Advisory("GHSA-1", "Lib", UpToFix, severity: "MODERATE"));
        await SetRecapHourAsync("09:00");
        await PassAsync();
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());
        Assert.Equal(["lib"], NewOnes(Assert.Single(Events())));

        AdvanceClock(TimeSpan.FromDays(1));
        await MoveItemAsync(owner, item, "lib", "1.5.0");
        await PassAsync();
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());

        // Still the same vulnerability in the same project: no second mail, and the new match is marked as told.
        Assert.Single(Events());
        Assert.NotNull(Assert.Single(await MatchesAsync(owner.ProjectId), match => match.ClosedAt is null).NotifiedAt);
    }

    [Fact]
    public async Task AMediumOneThatComesBackAfterAMoveThenAFix_IsToldAgainInTheNextRecap()
    {
        // Verifier's scenario 1 (lot cvm1) for a less grave one: told, moved (continued, not told), fixed, then back to the first
        // version. The reopened match opened after the fix of the other one: it is new again in the 07:00 mail.
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        var item = await AddItemAsync(owner, "lib", "1.0.0");
        await ApplyAsync(Advisory("GHSA-1", "Lib", UpToFix, severity: "MODERATE"));
        await SetRecapHourAsync("09:00");
        await PassAsync();
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());
        Assert.Equal(["lib"], NewOnes(Assert.Single(Events())));

        AdvanceClock(TimeSpan.FromDays(1));
        var moved = await MoveItemAsync(owner, item, "lib", "1.5.0");
        await PassAsync();
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());
        Assert.Single(Events());

        AdvanceClock(TimeSpan.FromDays(1));
        var fixedItem = await MoveItemAsync(owner, moved, "lib", "2.0.0");
        await PassAsync();
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());
        Assert.Single(Events());

        AdvanceClock(TimeSpan.FromDays(1));
        await MoveItemAsync(owner, fixedItem, "lib", "1.0.0");
        await PassAsync();
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());

        var events = Events();
        Assert.Equal(2, events.Count);
        Assert.Equal(["lib"], NewOnes(events[1]));
    }

    [Theory]
    [InlineData("2026-12-14T05:59:00Z", "2026-12-14T06:00:00Z", "2026-12-14T06:30:00Z")]
    [InlineData("2027-07-14T04:59:00Z", "2027-07-14T05:00:00Z", "2027-07-14T05:30:00Z")]
    public async Task TheRecap_LeavesAtSevenParisWallClock_InWinterAndInSummer(string before, string at, string afterWindow)
    {
        // No recap setting at all: the defaults (07:00 Europe/Paris) decide. Winter is UTC+1, summer UTC+2.
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        await AddItemAsync(owner, "lib", "1.0.0");
        await ApplyAsync(Advisory("GHSA-1", "Lib", UpToFix, severity: "MODERATE"));
        await PassAsync();

        SetClock(DateTimeOffset.Parse(before, CultureInfo.InvariantCulture));
        Assert.Equal(DailyRecapScheduleOutcome.NotYet, await NightAsync());
        SetClock(DateTimeOffset.Parse(at, CultureInfo.InvariantCulture));
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());
        Assert.Equal(["lib"], NewOnes(Assert.Single(Events())));

        // The day after, past the send window: nothing leaves late.
        SetClock(DateTimeOffset.Parse(afterWindow, CultureInfo.InvariantCulture).AddDays(1));
        Assert.Equal(DailyRecapScheduleOutcome.Missed, await NightAsync());
    }
}
