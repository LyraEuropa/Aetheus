// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.DailyRecap;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Notifications;
using Aetheus.Shared.Components.VulnerabilityWatch;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// The host system CVE in the daily CVE mail on PostgreSQL (recette R-41, point 4): the findings of the servers of a
/// project are told with that project, once, by the same rule as its packages (user decision 2026-12-14: the new less grave
/// ones, Medium or Low, and a grave one whose immediate mail failed are new here, the grave ones told at once since the last
/// daily mail are recalled as already sent; nothing new and nothing sent since, no mail), and given back when the send fails. Real digest, schedule, claim and project/server links;
/// the host findings are stored directly (their computation is proved in <c>ServerHostVulnerabilityHttpIntegrationTests</c>)
/// and only the delivery of the event is recorded instead of made, so the recipients and the SMTP delivery are not proved here.
/// </summary>
public sealed class CveWatchHostNightlyMailIntegrationTests(PostgresFixture fixture) : CveWatchHostTestBase(fixture)
{
    private static JsonElement ProjectOf(JsonElement payload, int projectId) =>
        payload.GetProperty("Projects").EnumerateArray().Single(project => project.GetProperty("ProjectId").GetInt32() == projectId);

    [Fact]
    public async Task AHostFinding_IsToldWithTheProjectOfItsServer_OnceAndOnlyWhenWorthAMail()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        var attached = await SeedServerAsync(owner.OrganizationId, "srv-attached", owner.ProjectId);
        var alone = await SeedServerAsync(owner.OrganizationId, "srv-alone", projectId: null);
        await ApplyAsync(
            Advisory("GHSA-1", "openssl", UpToFix, severity: "CRITICAL"),
            Advisory("GHSA-2", "zlib", UpToFix, severity: "MODERATE", cve: "CVE-2099-0002"),
            Advisory("GHSA-3", "bash", UpToFix, severity: null, cve: "CVE-2099-0003"));
        var grave = await AddFindingAsync(attached, "GHSA-1", "openssl", "3.0.13-0ubuntu3.4");
        var medium = await AddFindingAsync(attached, "GHSA-2", "zlib", "1.3-1");
        var unrated = await AddFindingAsync(attached, "GHSA-3", "bash", "5.2-1");
        var ofNoProject = await AddFindingAsync(alone, "GHSA-1", "openssl", null);
        await SetRecapHourAsync("09:00");

        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());

        // One event, a section of the server carrying the CVE of its host: the Medium one (only ever told here) and the
        // Critical one no immediate mail told (stored directly) are new; the one with no published severity and the one of a
        // server that belongs to no project are not in it.
        var night = Assert.Single(Events());
        Assert.True(night.GetProperty("Digest").GetBoolean());
        var block = ProjectOf(night, owner.ProjectId);
        Assert.Equal(0, block.GetProperty("VulnerabilityCount").GetInt32());
        Assert.False(block.TryGetProperty("HostVulnerabilityCount", out _), "the project block holds no host vulnerability");
        var section = ServerSection(night);
        Assert.Equal(2, section.GetProperty("VulnerabilityCount").GetInt32());
        Assert.Equal(attached, section.GetProperty("ServerId").GetInt32());
        Assert.Equal("srv-attached", section.GetProperty("ServerName").GetString());
        Assert.Equal(owner.ProjectId, Assert.Single(section.GetProperty("ProjectIds").EnumerateArray()).GetInt32());
        Assert.Equal(2, section.GetProperty("NewCount").GetInt32());
        Assert.Equal(0, section.GetProperty("AlreadySentCount").GetInt32());
        Assert.Equal("Critical", section.GetProperty("Severity").GetString());
        Assert.NotNull(await NotifiedAtAsync(grave));
        Assert.NotNull(await NotifiedAtAsync(medium));
        Assert.Null(await NotifiedAtAsync(unrated));
        Assert.Null(await NotifiedAtAsync(ofNoProject));

        // The next day they are still open and nothing is new: no second mail.
        AdvanceClock(TimeSpan.FromDays(1));
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());
        Assert.Single(Events());
    }

    [Fact]
    public async Task AGraveHostFindingToldByTheRecapOnARunningClock_IsNotRecalledByTheNextOne()
    {
        // On a real clock the schedule and the digest never read the same instant: the recap must claim what it tells at the
        // instant it records as its own, not at a later one, or the next recap recalls it as already sent.
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        var server = await SeedServerAsync(owner.OrganizationId, "srv-attached", owner.ProjectId);
        await ApplyAsync(Advisory("GHSA-1", "openssl", UpToFix, severity: "CRITICAL"));
        var grave = await AddFindingAsync(server, "GHSA-1", "openssl", "3.0.13-0ubuntu3.4");
        await SetRecapHourAsync("09:00");

        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightOnARunningClockAsync());
        Assert.Equal(1, ServerSection(Assert.Single(Events())).GetProperty("NewCount").GetInt32());
        Assert.NotNull(await NotifiedAtAsync(grave));

        AdvanceClock(TimeSpan.FromDays(1));
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightOnARunningClockAsync());
        Assert.Single(Events());
    }

    [Fact]
    public async Task AGraveHostFindingSentAtOnce_IsRecalledInTheNextRecap_MarkedAlreadySent_WithTheNewMediumAndLowOnes_AndNotInTheOneAfter()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        var server = await SeedServerAsync(owner.OrganizationId, "srv-attached", owner.ProjectId);
        await AddHostAdvisoryAsync("UBUNTU-CVE-1", "openssl", "3.0.13-0ubuntu3.4", AnalysisSeverity.High);
        await AddHostAdvisoryAsync("UBUNTU-CVE-2", "zlib", "1:1.3.dfsg-3.1ubuntu3", AnalysisSeverity.Medium);
        await AddHostAdvisoryAsync("UBUNTU-CVE-3", "curl", "8.5.0-2ubuntu10.7", AnalysisSeverity.Low);
        await SetRecapHourAsync("10:00");

        await HostPassAsync(server, ("openssl", "3.0.13-0ubuntu3.3"), ("zlib", "1:1.3.dfsg-3.1ubuntu2"), ("curl", "8.5.0-2ubuntu10.6"));

        // The High left at once, alone.
        var immediate = Assert.Single(Events());
        Assert.False(immediate.GetProperty("Digest").GetBoolean());
        Assert.Equal(1, ServerSection(immediate).GetProperty("VulnerabilityCount").GetInt32());
        Assert.Equal("High", ServerSection(immediate).GetProperty("Severity").GetString());

        AdvanceClock(TimeSpan.FromHours(1));
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());

        // The recap tells the Medium and the Low as new, and the High again, marked as already sent (not as new).
        var recap = Events()[1];
        Assert.True(recap.GetProperty("Digest").GetBoolean());
        var section = ServerSection(recap);
        Assert.Equal(3, section.GetProperty("VulnerabilityCount").GetInt32());
        Assert.Equal(2, section.GetProperty("NewCount").GetInt32());
        Assert.Equal(1, section.GetProperty("AlreadySentCount").GetInt32());
        Assert.All(await HostFindingsAsync(server), finding => Assert.NotNull(finding.NotifiedAt));

        // The next day: nothing new and nothing sent at once since the last recap, so no mail.
        AdvanceClock(TimeSpan.FromDays(1));
        await HostPassAsync(server, ("openssl", "3.0.13-0ubuntu3.3"), ("zlib", "1:1.3.dfsg-3.1ubuntu2"), ("curl", "8.5.0-2ubuntu10.6"));
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());
        Assert.Equal(2, Events().Count);
    }

    [Fact]
    public async Task ANightThatFailsToSend_GivesTheHostFindingsBack_SoTheNextNightTellsThem()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        var server = await SeedServerAsync(owner.OrganizationId, "srv-attached", owner.ProjectId);
        await ApplyAsync(Advisory("GHSA-1", "openssl", UpToFix, severity: "CRITICAL"));
        var finding = await AddFindingAsync(server, "GHSA-1", "openssl", "3.0.13-0ubuntu3.4");
        await SetRecapHourAsync("09:00");
        FailNextSend = new InvalidOperationException("the notification service is down");

        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());

        Assert.Empty(Events());
        Assert.Null(await NotifiedAtAsync(finding));

        AdvanceClock(TimeSpan.FromDays(1));
        Assert.Equal(DailyRecapScheduleOutcome.Due, await NightAsync());
        Assert.Equal(1, ServerSection(Assert.Single(Events())).GetProperty("VulnerabilityCount").GetInt32());
    }
}
