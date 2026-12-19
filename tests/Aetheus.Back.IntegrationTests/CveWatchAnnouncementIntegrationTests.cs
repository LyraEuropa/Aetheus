// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Analysis;
using Aetheus.Shared.Components.Notifications;
using Aetheus.Shared.Components.VulnerabilityWatch;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// The immediate announcement of the vulnerability watch on PostgreSQL (PLAN-004, recette R-25 and R-26): after a pass,
/// ONE <c>analysis.cve.detected</c> event for all the projects, for the NEW severe matches only (exploited or Critical);
/// a published High waits for the nightly mail. Never repeated for a match already announced, repeated for a match that
/// came back. Everything goes through the real matching, the real publication and the real announcement; only the
/// delivery of the event is recorded instead of made, so what these tests do not prove is the recipients, the SMTP
/// delivery and the inbox (the narrowing per recipient is proved on its own in <c>UserNotificationDigestTests</c>).
/// </summary>
public sealed class CveWatchAnnouncementIntegrationTests(PostgresFixture fixture) : CveWatchTestBase(fixture)
{
    private static readonly DateTime FirstPassAt = new(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc);

    private IEnumerable<JsonElement> Events() =>
        Sent.Where(sent => sent.EventType == NotificationEventTypes.CveDetected).Select(sent => JsonDocument.Parse(sent.Json).RootElement.Clone());

    private static JsonElement ProjectOf(JsonElement payload, int projectId) =>
        payload.GetProperty("Projects").EnumerateArray().Single(project => project.GetProperty("ProjectId").GetInt32() == projectId);

    private static string[] Listed(JsonElement project) =>
        [.. project.GetProperty("Vulnerabilities").EnumerateArray().Select(item => item.GetProperty("RuleId").GetString() + " " + item.GetProperty("PackageName").GetString())];

    [Fact]
    public async Task SeveralProjects_AreToldInOneEvent_NotOnePerProject_TheWorstFirst()
    {
        await ResetAndMigrateAsync();
        var alpha = await SeedProjectAsync("Alpha");
        var beta = await SeedProjectAsync("Beta");
        await AddItemAsync(alpha, "liba", "1.0.0");
        await AddItemAsync(alpha, "libb", "1.0.0");
        await AddItemAsync(beta, "liba", "1.0.0");
        await ApplyAsync(
            Advisory("GHSA-1", "LibA", UpToFix, severity: "CRITICAL"),
            Advisory("GHSA-2", "LibB", UpToFix, severity: "CRITICAL", cve: "CVE-2099-0002"));

        await PassAsync();

        // R-26: three matches in two projects leave in ONE event, not two.
        var only = Assert.Single(Events());
        Assert.False(only.GetProperty("Digest").GetBoolean());
        Assert.Equal(2, only.GetProperty("Projects").GetArrayLength());
        var forAlpha = ProjectOf(only, alpha.ProjectId);
        Assert.Equal("Alpha", forAlpha.GetProperty("ProjectName").GetString());
        Assert.Equal(alpha.OrganizationId, forAlpha.GetProperty("OrganizationId").GetInt32());
        // R-8: liba is the same vulnerability in both projects, so it is told once in Shared; Alpha keeps only libb.
        Assert.Equal(1, forAlpha.GetProperty("VulnerabilityCount").GetInt32());
        Assert.Equal("Critical", forAlpha.GetProperty("Severity").GetString());
        Assert.Equal(["CVE-2099-0002 libb"], Listed(forAlpha));
        Assert.Equal(0, ProjectOf(only, beta.ProjectId).GetProperty("VulnerabilityCount").GetInt32());
        var shared = Assert.Single(only.GetProperty("Shared").EnumerateArray());
        Assert.Equal(new[] { alpha.ProjectId, beta.ProjectId }.Order(), shared.GetProperty("ProjectIds").EnumerateArray().Select(id => id.GetInt32()).Order());
        Assert.Equal(1, shared.GetProperty("VulnerabilityCount").GetInt32());
        Assert.Equal(Cve, shared.GetProperty("Vulnerabilities")[0].GetProperty("RuleId").GetString());
        Assert.Equal("2.0.0", shared.GetProperty("Vulnerabilities")[0].GetProperty("FixedVersion").GetString());
        Assert.All(await MatchesAsync(alpha.ProjectId), match => Assert.Equal(FirstPassAt, match.NotifiedAt));
        Assert.All(await MatchesAsync(beta.ProjectId), match => Assert.Equal(FirstPassAt, match.NotifiedAt));

        // The same pass again, and a pass long after: nothing is said twice.
        await PassAsync();
        AdvanceClock(TimeSpan.FromDays(2));
        await PassAsync();
        Assert.Single(Events());

        // Something new in one project: a new event, with only that project and only the new match.
        await ApplyAsync(Advisory("GHSA-3", "LibC", UpToFix, severity: "CRITICAL", cve: "CVE-2099-0003"));
        await AddItemAsync(alpha, "libc", "1.0.0");
        await PassAsync();
        var latest = Events().ToList();
        Assert.Equal(2, latest.Count);
        Assert.Equal(alpha.ProjectId, Assert.Single(latest[1].GetProperty("Projects").EnumerateArray()).GetProperty("ProjectId").GetInt32());
        Assert.Equal(["CVE-2099-0003 libc"], Listed(ProjectOf(latest[1], alpha.ProjectId)));
    }

    [Fact]
    public async Task ANewPublishedHigh_LeavesAtOnce_ThenNeverAgain_AtTheNextScansOrAfterARestart()
    {
        // User decision 2026-12-14: a grave vulnerability (Critical or High, or exploited) leaves at once, not at 07:00.
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        await AddItemAsync(owner, "lib", "1.0.0");
        await ApplyAsync(Advisory("GHSA-1", "Lib", UpToFix, severity: "HIGH"));

        await PassAsync();

        var only = Assert.Single(Events());
        Assert.False(only.GetProperty("Digest").GetBoolean());
        Assert.Equal([$"{Cve} lib"], Listed(ProjectOf(only, owner.ProjectId)));
        Assert.Equal("High", ProjectOf(only, owner.ProjectId).GetProperty("Severity").GetString());
        Assert.Equal(FirstPassAt, Assert.Single(await MatchesAsync(owner.ProjectId)).NotifiedAt);

        // Every pass builds a new context and a new announcement, as a restarted backend would: what was told is read
        // back from the database, so neither the next scan nor a scan days later mails it again.
        await PassAsync();
        AdvanceClock(TimeSpan.FromDays(3));
        await PassAsync();
        Assert.Single(Events());
    }

    [Fact]
    public async Task AGraveMatchWhosePackageMovesToAnotherAffectedVersion_IsNotAnnouncedAgain()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        var item = await AddItemAsync(owner, "lib", "1.0.0");
        await ApplyAsync(Advisory("GHSA-1", "Lib", UpToFix, severity: "HIGH"));
        await PassAsync();
        Assert.Single(Events());

        AdvanceClock(TimeSpan.FromDays(1));
        await MoveItemAsync(owner, item, "lib", "1.5.0");
        await PassAsync();

        Assert.Single(Events());
    }

    [Fact]
    public async Task ALowMatch_LeavesNoImmediateMail_LikeAMediumOne()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        await AddItemAsync(owner, "low", "1.0.0");
        await AddItemAsync(owner, "medium", "1.0.0");
        await ApplyAsync(
            Advisory("GHSA-1", "Low", UpToFix, severity: "LOW", cve: "CVE-2099-0001"),
            Advisory("GHSA-2", "Medium", UpToFix, severity: "MODERATE", cve: "CVE-2099-0002"));

        await PassAsync();

        Assert.Empty(Events());
        Assert.All(await MatchesAsync(owner.ProjectId), match => Assert.Null(match.NotifiedAt));
    }

    [Fact]
    public async Task OnlyAMatchWorthAMail_IsAnnounced_AMediumOneANoPublishedSeverityOneOrAToVerifyOneIsNot()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        await AddItemAsync(owner, "medium", "1.0.0");
        await AddItemAsync(owner, "unpublished", "1.0.0");
        await AddItemAsync(owner, "toverify", "1.0.0");
        await ApplyAsync(
            Advisory("GHSA-1", "Medium", UpToFix, severity: "MODERATE", cve: "CVE-2099-0001"),
            Advisory("GHSA-2", "Unpublished", UpToFix, severity: null, cve: "CVE-2099-0002"),
            Advisory("GHSA-3", "ToVerify", Unreadable, cve: "CVE-2099-0003"));

        await PassAsync();

        Assert.Empty(Events());
        var matches = await MatchesAsync(owner.ProjectId);
        Assert.Equal(3, matches.Count);
        Assert.All(matches, match => Assert.Null(match.NotifiedAt));
        await using (var db = NewContext())
        {
            // Exploited in the wild: what the KEV feed would set. The advisory itself is unchanged.
            var advisory = await db.VulnerabilityAdvisories.SingleAsync(row => row.ExternalId == "GHSA-2", Ct);
            Assert.False(advisory.SeverityPublished);
            Assert.Equal(AnalysisSeverity.High, advisory.Severity);
            advisory.KevAddedAt = new DateTime(2026, 10, 30, 0, 0, 0, DateTimeKind.Utc);
            await db.SaveChangesAsync(Ct);
        }

        await PassAsync();

        // Exploited, and not even published: it does not wait for the night.
        var exploited = ProjectOf(Assert.Single(Events()), owner.ProjectId);
        Assert.Equal(["CVE-2099-0002 unpublished"], Listed(exploited));
        Assert.Equal(1, exploited.GetProperty("ExploitedCount").GetInt32());
        Assert.True(exploited.GetProperty("Vulnerabilities")[0].GetProperty("Exploited").GetBoolean());
    }

    [Fact]
    public async Task AFindingSomeoneDecidedOn_IsNotAnnouncedAgain_WhenThePackageMovesButStaysAffected()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        var item = await AddItemAsync(owner, "lib", "1.0.0");
        await ApplyAsync(Advisory("GHSA-1", "Lib", UpToFix, severity: "CRITICAL"));
        await PassAsync();
        Assert.Single(Events());
        await using (var db = NewContext())
        {
            // The decision of a reviewer, as the governance sets it; not made through the decision service here.
            (await db.AnalysisFindings.SingleAsync(finding => finding.ProjectId == owner.ProjectId, Ct)).Status = AnalysisFindingStatus.Accepted;
            await db.SaveChangesAsync(Ct);
        }

        await MoveItemAsync(owner, item, "lib", "1.5.0");
        await PassAsync();

        Assert.Single(Events());
        var matches = await MatchesAsync(owner.ProjectId);
        var current = Assert.Single(matches, match => match.ClosedAt is null);
        Assert.Equal("1.5.0", current.Version);
        Assert.Null(current.NotifiedAt);
    }

    [Fact]
    public async Task AMatchThatComesBackAfterAFix_IsAnnouncedAgain()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        var item = await AddItemAsync(owner, "lib", "1.0.0");
        await ApplyAsync(Advisory("GHSA-1", "Lib", UpToFix, severity: "CRITICAL"));
        await PassAsync();
        Assert.Single(Events());

        var fixedItem = await MoveItemAsync(owner, item, "lib", "2.0.0");
        await PassAsync();
        Assert.Single(Events());
        Assert.NotNull(Assert.Single(await MatchesAsync(owner.ProjectId)).ClosedAt);

        AdvanceClock(TimeSpan.FromDays(1));
        await MoveItemAsync(owner, fixedItem, "lib", "1.0.0");
        await PassAsync();

        var events = Events().ToList();
        Assert.Equal(2, events.Count);
        Assert.Equal([$"{Cve} lib"], Listed(ProjectOf(events[1], owner.ProjectId)));
        var match = Assert.Single(await MatchesAsync(owner.ProjectId));
        Assert.Null(match.ClosedAt);
        Assert.Equal(FirstPassAt.AddDays(1), match.NotifiedAt);
    }

    [Fact]
    public async Task AVulnerabilityThatComesBackAfterAMoveThenAFix_IsAnnouncedAgain()
    {
        // Verifier's scenario 1 (lot cvm1): the first match is told, the package moves to another affected version (the new
        // match continues it, no mail), the fix closes the second one, then the regression reopens the first one. Its first
        // instant is older than the fix, but it opened again after it: the vulnerability came back, that is news.
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        var item = await AddItemAsync(owner, "lib", "1.0.0");
        await ApplyAsync(Advisory("GHSA-1", "Lib", UpToFix, severity: "HIGH"));
        await PassAsync();
        Assert.Single(Events());

        AdvanceClock(TimeSpan.FromDays(1));
        var moved = await MoveItemAsync(owner, item, "lib", "1.5.0");
        await PassAsync();
        Assert.Single(Events());

        AdvanceClock(TimeSpan.FromDays(1));
        var fixedItem = await MoveItemAsync(owner, moved, "lib", "2.0.0");
        await PassAsync();
        Assert.All(await MatchesAsync(owner.ProjectId), match => Assert.NotNull(match.ClosedAt));

        AdvanceClock(TimeSpan.FromDays(1));
        await MoveItemAsync(owner, fixedItem, "lib", "1.0.0");
        await PassAsync();

        var events = Events().ToList();
        Assert.Equal(2, events.Count);
        Assert.Equal([$"{Cve} lib"], Listed(ProjectOf(events[1], owner.ProjectId)));
        var reopened = Assert.Single(await MatchesAsync(owner.ProjectId), match => match.ClosedAt is null);
        Assert.Equal("1.0.0", reopened.Version);
        Assert.Equal(FirstPassAt.AddDays(3), reopened.NotifiedAt);

        // A move again, to the version already seen: the old closed match of 1.5.0 reopens on it, and the told one closes in the
        // same pass. A genuine move, so a reopened match is still a continuation when the other one was open at its reopening.
        AdvanceClock(TimeSpan.FromDays(1));
        var current = (await MatchesAsync(owner.ProjectId)).Count;
        await MoveItemAsync(owner, await CurrentItemAsync(owner.ProjectId), "lib", "1.5.0");
        await PassAsync();

        Assert.Equal(2, Events().Count());
        Assert.Equal(current, (await MatchesAsync(owner.ProjectId)).Count);
        var again = Assert.Single(await MatchesAsync(owner.ProjectId), match => match.ClosedAt is null);
        Assert.Equal("1.5.0", again.Version);
        Assert.Equal(FirstPassAt.AddDays(4), again.NotifiedAt);
    }

    private async Task<int> CurrentItemAsync(int projectId)
    {
        await using var db = NewContext();
        return await db.ProjectInventoryItems.Where(item => item.ProjectId == projectId).Select(item => item.Id).SingleAsync(Ct);
    }

    [Fact]
    public async Task OneOfTwoFixedCopiesOfAPackage_ComingBack_IsAnnouncedAgain()
    {
        // Verifier's scenario 2 (lot cvm1): the same package in two inventories of one project (two lock files), both told,
        // both fixed in the same pass, then only one regresses. The other one was closed by the fix, before this reopening.
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        var other = await AddInventoryAsync(owner, ProjectInventoryOrigin.Repository);
        var first = await AddItemAsync(owner, "lib", "1.0.0");
        var second = await AddItemAsync(other, "lib", "1.0.0");
        await ApplyAsync(Advisory("GHSA-1", "Lib", UpToFix, severity: "CRITICAL"));
        await PassAsync();
        Assert.Single(Events());
        Assert.Equal(2, (await MatchesAsync(owner.ProjectId)).Count(match => match.NotifiedAt == FirstPassAt));

        AdvanceClock(TimeSpan.FromDays(1));
        var firstFixed = await MoveItemAsync(owner, first, "lib", "2.0.0");
        await MoveItemAsync(other, second, "lib", "2.0.0");
        await PassAsync();
        Assert.All(await MatchesAsync(owner.ProjectId), match => Assert.NotNull(match.ClosedAt));

        AdvanceClock(TimeSpan.FromDays(1));
        await MoveItemAsync(owner, firstFixed, "lib", "1.0.0");
        await PassAsync();

        var events = Events().ToList();
        Assert.Equal(2, events.Count);
        Assert.Equal([$"{Cve} lib"], Listed(ProjectOf(events[1], owner.ProjectId)));
        Assert.Equal(FirstPassAt.AddDays(2), Assert.Single(await MatchesAsync(owner.ProjectId), match => match.ClosedAt is null).NotifiedAt);
    }

    /// <summary>A second inventory of the same project (another origin), as a second lock file or repository gives one.</summary>
    private async Task<(int OrganizationId, int ProjectId, int InventoryId)> AddInventoryAsync(
        (int OrganizationId, int ProjectId, int InventoryId) owner, ProjectInventoryOrigin origin)
    {
        await using var db = NewContext();
        var inventory = new ProjectInventory
        {
            OrganizationId = owner.OrganizationId,
            ProjectId = owner.ProjectId,
            Origin = origin,
            ReadAt = new DateTime(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc),
            ChangedAt = new DateTime(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc)
        };
        db.ProjectInventories.Add(inventory);
        await db.SaveChangesAsync(Ct);
        return (owner.OrganizationId, owner.ProjectId, inventory.Id);
    }

    [Fact]
    public async Task ASendThatFails_LeavesTheMatchesToTheNextPass()
    {
        await ResetAndMigrateAsync();
        var alpha = await SeedProjectAsync("Alpha");
        var beta = await SeedProjectAsync("Beta");
        await AddItemAsync(alpha, "lib", "1.0.0");
        await AddItemAsync(beta, "lib", "1.0.0");
        await ApplyAsync(Advisory("GHSA-1", "Lib", UpToFix, severity: "CRITICAL"));
        FailNextSend = new InvalidOperationException("the notification service is down");

        // The advisory half only: a whole pass raises the event twice, and the second raising would retry at once.
        await PassAsync(advisoriesOnly: true);

        // The one event failed and was given back: neither project is marked.
        Assert.Empty(Events());
        Assert.Null(Assert.Single(await MatchesAsync(alpha.ProjectId)).NotifiedAt);
        Assert.Null(Assert.Single(await MatchesAsync(beta.ProjectId)).NotifiedAt);

        await PassAsync(advisoriesOnly: true);

        Assert.Equal(2, Assert.Single(Events()).GetProperty("Projects").GetArrayLength());
        Assert.NotNull(Assert.Single(await MatchesAsync(alpha.ProjectId)).NotifiedAt);
        Assert.NotNull(Assert.Single(await MatchesAsync(beta.ProjectId)).NotifiedAt);
    }

    [Fact]
    public async Task TwoPassesClaimingTheSameMatches_AnnounceThemOnce()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        await AddItemAsync(owner, "lib", "1.0.0");
        await ApplyAsync(Advisory("GHSA-1", "Lib", UpToFix));
        await PassAsync();
        await using var first = NewContext();
        await using var second = NewContext();
        var ids = (await MatchesAsync(owner.ProjectId)).Select(match => match.Id).ToList();
        await using (var db = NewContext())
        {
            await db.VulnerabilityMatches.ExecuteUpdateAsync(update => update.SetProperty(match => match.NotifiedAt, (DateTime?)null), Ct);
        }

        var claims = await Task.WhenAll(
            new CveWatchAnnouncementRepository(first).ClaimAsync(ids, FirstPassAt.AddHours(1), Ct),
            new CveWatchAnnouncementRepository(second).ClaimAsync(ids, FirstPassAt.AddHours(1), Ct));

        Assert.Equal(1, claims.Count(claim => claim.Count > 0));
        Assert.Equal(ids, claims.Single(claim => claim.Count > 0));
    }
}
