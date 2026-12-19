// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// The immediate mail of a server's host system CVE on PostgreSQL (user decision 2026-12-14, applied to the host systems
/// by lot cvm2): a new grave host finding (exploited, Critical or High) leaves at once, once, whatever scans or restarts
/// follow; it leaves again when it comes back after a fix, not when the package only moves to another affected version; a
/// Medium or Low one never leaves at once. Real report, matching, event, announcement and claim; only the delivery of the
/// event is recorded instead of made, so the recipients and the SMTP delivery are not proved here.
/// </summary>
public sealed class CveWatchHostImmediateMailIntegrationTests(PostgresFixture fixture) : CveWatchHostTestBase(fixture)
{
    private const string Vulnerable = "3.0.13-0ubuntu3.3";
    private const string Fixed = "3.0.13-0ubuntu3.4";

    private static string[] Severities(JsonElement payload) =>
        [.. payload.GetProperty("Servers").EnumerateArray().Select(server => server.GetProperty("Severity").GetString()!)];

    [Fact]
    public async Task ANewCriticalHostFinding_LeavesAtOnce_ThenNeverAgain_AtTheNextScansOrAfterARestart()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        var server = await SeedServerAsync(owner.OrganizationId, "srv-attached", owner.ProjectId);
        await AddHostAdvisoryAsync("UBUNTU-CVE-1", "openssl", Fixed, AnalysisSeverity.Critical);

        await HostPassAsync(server, ("openssl", Vulnerable));

        var immediate = Assert.Single(Events());
        Assert.False(immediate.GetProperty("Digest").GetBoolean());
        var section = ServerSection(immediate);
        Assert.Equal(server, section.GetProperty("ServerId").GetInt32());
        Assert.Equal(1, section.GetProperty("VulnerabilityCount").GetInt32());
        Assert.Equal("Critical", section.GetProperty("Severity").GetString());
        Assert.Equal(owner.ProjectId, Assert.Single(section.GetProperty("ProjectIds").EnumerateArray()).GetInt32());
        Assert.NotNull(Assert.Single(await HostFindingsAsync(server)).NotifiedAt);

        // Every pass builds a new service and context (as a restart does): the finding stays and is not told again.
        AdvanceClock(TimeSpan.FromHours(1));
        await HostPassAsync(server, ("openssl", Vulnerable));
        AdvanceClock(TimeSpan.FromDays(1));
        await HostPassAsync(server, ("openssl", Vulnerable));
        Assert.Single(Events());
    }

    [Fact]
    public async Task AnExploitedOrPublishedHighHostFinding_LeavesAtOnce_AMediumALowOrAnUnratedOneDoesNot()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        var server = await SeedServerAsync(owner.OrganizationId, "srv-attached", owner.ProjectId);
        await AddHostAdvisoryAsync("UBUNTU-CVE-1", "openssl", Fixed, AnalysisSeverity.High);
        await AddHostAdvisoryAsync("UBUNTU-CVE-2", "sudo", "1.9.15p5-3ubuntu5.1", AnalysisSeverity.Low, kev: true);
        await AddHostAdvisoryAsync("UBUNTU-CVE-3", "zlib", "1:1.3.dfsg-3.1ubuntu3", AnalysisSeverity.Medium);
        await AddHostAdvisoryAsync("UBUNTU-CVE-4", "curl", "8.5.0-2ubuntu10.7", AnalysisSeverity.Low);
        await AddHostAdvisoryAsync("UBUNTU-CVE-5", "bash", "5.2.21-2ubuntu4.1", AnalysisSeverity.High, published: false);

        await HostPassAsync(server,
            ("openssl", Vulnerable), ("sudo", "1.9.15p5-3ubuntu5"), ("zlib", "1:1.3.dfsg-3.1ubuntu2"),
            ("curl", "8.5.0-2ubuntu10.6"), ("bash", "5.2.21-2ubuntu4"));

        // The High and the exploited Low left at once (one event, the server's section counting them); the others wait.
        var immediate = Assert.Single(Events());
        var section = ServerSection(immediate);
        Assert.Equal(2, section.GetProperty("VulnerabilityCount").GetInt32());
        Assert.Equal(1, section.GetProperty("ExploitedCount").GetInt32());
        var told = (await HostFindingsAsync(server)).Where(finding => finding.NotifiedAt != null).Select(finding => finding.PackageName).Order();
        Assert.Equal(["openssl", "sudo"], told);
    }

    [Fact]
    public async Task AGraveHostFindingThatComesBackAfterAFix_LeavesAgain()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        var server = await SeedServerAsync(owner.OrganizationId, "srv-attached", owner.ProjectId);
        await AddHostAdvisoryAsync("UBUNTU-CVE-1", "openssl", Fixed, AnalysisSeverity.Critical);
        await HostPassAsync(server, ("openssl", Vulnerable));
        Assert.Single(Events());

        // Fixed: the finding goes, nothing is mailed.
        AdvanceClock(TimeSpan.FromHours(1));
        await HostPassAsync(server, ("openssl", Fixed));
        Assert.Empty(await HostFindingsAsync(server));
        Assert.Single(Events());

        // Back to the vulnerable version (a downgrade, a restored image): it is news again.
        AdvanceClock(TimeSpan.FromHours(1));
        await HostPassAsync(server, ("openssl", Vulnerable));
        Assert.Equal(2, Events().Count);
        Assert.Equal(["Critical"], Severities(Events()[1]));
        Assert.False(Events()[1].GetProperty("Digest").GetBoolean());
    }

    [Fact]
    public async Task AGraveHostFindingWhosePackageMovesToAnotherAffectedVersion_IsNotToldAgain_ButIsAfterAFix()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        var server = await SeedServerAsync(owner.OrganizationId, "srv-attached", owner.ProjectId);
        await AddHostAdvisoryAsync("UBUNTU-CVE-1", "openssl", Fixed, AnalysisSeverity.Critical);
        await HostPassAsync(server, ("openssl", "3.0.13-0ubuntu3.1"));
        var first = Assert.Single(await HostFindingsAsync(server));
        Assert.Single(Events());

        // An update that stays below the fix: a new row for the new version, the same vulnerability, no second mail.
        AdvanceClock(TimeSpan.FromHours(1));
        await HostPassAsync(server, ("openssl", Vulnerable));
        var moved = Assert.Single(await HostFindingsAsync(server));
        Assert.NotEqual(first.Id, moved.Id);
        Assert.Equal(first.NotifiedAt, moved.NotifiedAt);
        Assert.Single(Events());

        // Then fixed, then back: told again.
        await HostPassAsync(server, ("openssl", Fixed));
        AdvanceClock(TimeSpan.FromHours(1));
        await HostPassAsync(server, ("openssl", Vulnerable));
        Assert.Equal(2, Events().Count);
    }

    [Fact]
    public async Task AServerAttachedToNoProject_MailsNobody_AndItsFindingStaysUntold()
    {
        await ResetAndMigrateAsync();
        var owner = await SeedProjectAsync("Alpha");
        var alone = await SeedServerAsync(owner.OrganizationId, "srv-alone", projectId: null);
        await AddHostAdvisoryAsync("UBUNTU-CVE-1", "openssl", Fixed, AnalysisSeverity.Critical);

        await HostPassAsync(alone, ("openssl", Vulnerable));

        Assert.Empty(Events());
        Assert.Null(Assert.Single(await HostFindingsAsync(alone)).NotifiedAt);
    }
}
