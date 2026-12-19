// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Analysis.DependencyUpdates;
using Aetheus.Back.Components.Inventory;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Components.Pipelines.Events;
using Aetheus.Back.Components.VulnerabilityWatch;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services.DomainEvents;
using Aetheus.Shared.Components.Notifications;
using Aetheus.Shared.Components.VulnerabilityWatch;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Analysis;

/// <summary>
/// O-23: a NuGet audit warning in a CI or QA run log starts the update of that package the same day (a feed pass requested now), once per
/// package and version, or tells the project what to pin by hand when the watch already matched the advisory and the inventory does not hold
/// the package. The rows are real EF rows (in memory); the feed service and the notifications are doubles, so no real pass nor mail is proved
/// here.
/// </summary>
public sealed class NuGetAuditTriggerTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 21, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Line = "  /src/App/App.csproj : warning NU1903: Package 'System.Text.Json' 8.0.4 has a known high severity vulnerability, https://github.com/advisories/GHSA-8g4q-xg66-9fp4";

    private readonly AppDbContext _db;
    private readonly IVulnerabilitySyncService _feeds = Substitute.For<IVulnerabilitySyncService>();
    private readonly INotificationService _notifications = Substitute.For<INotificationService>();
    private readonly FakeTimeProvider _clock = new(Now);
    private readonly NuGetAuditTriggerMemory _memory;

    /// <summary>The repositories as the trigger reads the head of the integration branch: <c>develop</c> of any repository is at
    /// <see cref="DevelopHead"/>, the commit the seeded inventories were read at, unless a test moves it.</summary>
    private readonly IProjectSourceReader _sources = Substitute.For<IProjectSourceReader>();
    private const string DevelopHead = "c0ffee0000000000000000000000000000000001";
    private int _nextRun = 100;

    public NuGetAuditTriggerTests()
    {
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options, _clock);
        _memory = new NuGetAuditTriggerMemory(_clock);
        _feeds.RequestAsync(Arg.Any<CancellationToken>()).Returns(VulnerabilityPassRequestOutcome.Requested);
        MoveDevelopTo(DevelopHead);
        _db.Projects.Add(new Project { Id = 3, OrganizationId = 2, Name = "Shop", Description = "d", DefaultBranch = "develop", DependencyUpdatesEnabled = true });
        _db.Pipelines.AddRange(
            new Pipeline { Id = 11, ProjectId = 3, Name = "shop-ci", TemplateReferenceName = "application-ci" },
            new Pipeline { Id = 14, ProjectId = 3, Name = "shop-qa", TemplateReferenceName = "application-qa" },
            new Pipeline { Id = 15, ProjectId = 3, Name = "shop-nightly" });
        _db.Servers.Add(new Server { Id = 1, Name = "srv", Hostname = "host" });
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private NuGetAuditTrigger Trigger()
    {
        var repository = new DependencyUpdateRepository(_db);
        return new NuGetAuditTrigger(repository, _feeds, new DependencyUpdateNotices(_notifications, repository), _memory, _sources, _clock,
            NullLogger<NuGetAuditTrigger>.Instance);
    }

    /// <summary><c>develop</c> of every repository now points to <paramref name="head"/> (null: it cannot be read).</summary>
    private void MoveDevelopTo(string? head) =>
        _sources.ReadTreeAsync(Arg.Any<int>(), "refs/heads/develop", Arg.Any<CancellationToken>())
            .Returns(head is null ? null : new ProjectSourceTree(head, []));

    /// <summary>A completed run of <paramref name="pipelineId"/> on <c>main</c> (the released version, V-1) whose one task logged
    /// <paramref name="lines"/>, handed to the trigger.</summary>
    private Task<int> RunAsync(int pipelineId, params string[] lines) => RunOnAsync("main", pipelineId, lines);

    /// <summary>A completed run of <paramref name="pipelineId"/> on <paramref name="branch"/> whose one task logged <paramref name="lines"/>,
    /// handed to the trigger.</summary>
    private async Task<int> RunOnAsync(string? branch, int pipelineId, params string[] lines)
    {
        var runId = await SeedRunAsync(pipelineId, lines, branch);
        await Trigger().ProcessAsync(new PipelineRunCompletedEvent(runId, PipelineStatus.Success), Ct);
        return runId;
    }

    /// <summary>A completed run of <paramref name="pipelineId"/> whose one task logged <paramref name="lines"/>.</summary>
    private async Task<int> SeedRunAsync(int pipelineId, string[] lines, string? branch = "main")
    {
        var runId = _nextRun++;
        _db.PipelineRuns.Add(new PipelineRun { Id = runId, PipelineId = pipelineId, Status = PipelineStatus.Success, BranchName = branch });
        _db.Tasks.Add(new ServerTask { Id = runId, Name = "build", ServerId = 1, Command = "dotnet build", PipelineRunId = runId });
        _db.TaskLogs.AddRange(lines.Select(line => new TaskLog { TaskId = runId, Message = line }));
        await _db.SaveChangesAsync(Ct);
        return runId;
    }

    private int PassRequests() => _feeds.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IVulnerabilitySyncService.RequestAsync));

    private List<(string EventType, JsonElement Payload)> Sent() =>
        [.. _notifications.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(INotificationService.SendEventAsync))
            .Select(call => ((string)call.GetArguments()[0]!, JsonSerializer.SerializeToElement(call.GetArguments()[1])))];

    private void SeedAdvisory(DateTime? matchedAt)
    {
        _db.VulnerabilityAdvisories.Add(new VulnerabilityAdvisory
        {
            Id = 70,
            Source = "OSV",
            ExternalId = "GHSA-8g4q-xg66-9fp4",
            ModifiedAt = Now.UtcDateTime,
            MatchedModifiedAt = matchedAt,
            AffectedPackages =
            [
                new VulnerabilityAffectedPackage
                {
                    Ecosystem = "NuGet", PackageName = "system.text.json", FixedVersion = "8.0.5",
                    RangesJson = """[{"type":"ECOSYSTEM","events":[{"introduced":"0"},{"fixed":"8.0.5"}]}]"""
                }
            ]
        });
        _db.SaveChanges();
    }

    // ---- parsing ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Parse_ReadsThePackageTheVersionAndTheAdvisory_OfAWarningOrAnError()
    {
        var findings = NuGetAuditWarnings.Parse([
            Line,
            "error NU1904: Package 'Microsoft.AspNetCore.Identity' 11.0.0 has a known critical severity vulnerability, https://github.com/advisories/GHSA-ABCD-1234-wxyz",
            // A localized SDK: only the code, the quoted id and the version after it are relied on.
            "avertissement NU1902 : Le package 'Bcl.Cryptography' 10.0.2 présente une vulnérabilité de gravité moyenne connue"
        ]);

        Assert.Equal(
            [
                new NuGetAuditFinding("System.Text.Json", "8.0.4", "GHSA-8g4q-xg66-9fp4", "NU1903"),
                new NuGetAuditFinding("Microsoft.AspNetCore.Identity", "11.0.0", "GHSA-abcd-1234-wxyz", "NU1904"),
                new NuGetAuditFinding("Bcl.Cryptography", "10.0.2", null, "NU1902")
            ],
            findings);
    }

    [Fact]
    public void Parse_KeepsOneFindingPerPackageAndVersion_AndIgnoresWhatIsNotAnAuditWarning()
    {
        var findings = NuGetAuditWarnings.Parse([
            Line,
            Line.Replace("System.Text.Json", "system.text.json", StringComparison.Ordinal),
            "warning NU1603: Package 'Foo' 1.0.0 depends on Bar (>= 1.0.0) but Bar 1.0.0 was not found.",
            "warning NU1900: Error occurred while getting package vulnerability data",
            "warning NU1903: Package 'Evil\" Condition=\"true' 1.0.0 has a known high severity vulnerability",
            "warning NU1903: Package 'Foo' 1.0.0x has a known high severity vulnerability"
        ]);

        Assert.Equal("System.Text.Json", Assert.Single(findings).PackageName);
    }

    // ---- the trigger --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ACiRunWithAnAuditWarning_RequestsAFeedPassNow_AndTheSamePackageInTheQaRunDoesNotAskAgain()
    {
        await RunAsync(11, "Restore complete", Line);
        await RunAsync(14, Line);

        Assert.Equal(1, PassRequests());
        Assert.Empty(Sent());
    }

    [Fact]
    public async Task ARunOfAnotherPipeline_OrOfAProjectWithUpdatesOff_DoesNothing()
    {
        await RunAsync(15, Line);
        (await _db.Projects.SingleAsync(project => project.Id == 3, Ct)).DependencyUpdatesEnabled = false;
        await _db.SaveChangesAsync(Ct);
        await RunAsync(11, Line);

        Assert.Equal(0, PassRequests());
        Assert.Empty(Sent());
    }

    [Fact]
    public async Task APackageTheProjectAlreadyHasAnOpenMatchFor_IsLeftToTheUpdateFlow()
    {
        _db.VulnerabilityMatches.Add(new VulnerabilityMatch
        {
            Id = 5,
            OrganizationId = 2,
            ProjectId = 3,
            AdvisoryId = 70,
            Ecosystem = "NuGet",
            PackageName = "system.text.json",
            Version = "8.0.4",
            Status = VulnerabilityMatchStatus.Affected,
            FixedVersion = "8.0.5",
            FirstMatchedAt = Now.UtcDateTime
        });
        await _db.SaveChangesAsync(Ct);

        await RunAsync(11, Line);

        Assert.Equal(0, PassRequests());
        Assert.Empty(Sent());
    }

    [Fact]
    public async Task AnAdvisoryTheWatchHoldsButHasNotMatchedYet_StillRequestsAPass()
    {
        SeedAdvisory(matchedAt: null);

        await RunAsync(11, Line);

        Assert.Equal(1, PassRequests());
        Assert.Empty(Sent());
    }

    /// <summary>An inventory of <paramref name="origin"/> read on <c>develop</c>, complete, holding the package once at <paramref name="version"/>.</summary>
    private void SeedInventory(ProjectInventoryOrigin origin, string version, int id) =>
        SeedInventory(origin, id, "develop", null, (version, true, "src/App/packages.lock.json"));

    /// <summary>A repository inventory read on <paramref name="branch"/>, with its gaps as stored (<paramref name="reason"/>), holding the package at
    /// each of <paramref name="items"/>.</summary>
    private void SeedRepositoryInventory(int id, string? branch, string? reason, params (string Version, bool IsDirect, string Source)[] items) =>
        SeedInventory(ProjectInventoryOrigin.Repository, id, branch, reason, items);

    private void SeedInventory(
        ProjectInventoryOrigin origin, int id, string? branch, string? reason, params (string Version, bool IsDirect, string Source)[] items) =>
        SeedInventory(origin, id, repositoryId: 1, branch, reason, items);

    /// <summary>An inventory of <paramref name="repositoryId"/>, read at <see cref="DevelopHead"/>.</summary>
    private void SeedInventory(
        ProjectInventoryOrigin origin, int id, int repositoryId, string? branch, string? reason, params (string Version, bool IsDirect, string Source)[] items)
    {
        _db.ProjectInventories.Add(new ProjectInventory
        {
            Id = id,
            OrganizationId = 2,
            ProjectId = 3,
            GitInternalRepoId = repositoryId,
            Origin = origin,
            Ref = branch,
            CommitSha = DevelopHead,
            ReadAt = Now.UtcDateTime,
            ChangedAt = Now.UtcDateTime,
            Coverage = reason is null ? ProjectInventoryCoverage.Complete : ProjectInventoryCoverage.Partial,
            Reason = reason,
            ItemCount = items.Length,
            Items =
            [
                .. items.Select((item, index) => new ProjectInventoryItem
                {
                    Id = (id * 10) + index,
                    OrganizationId = 2,
                    ProjectId = 3,
                    Ecosystem = "NuGet",
                    PackageName = "system.text.json",
                    Version = item.Version,
                    PackageUrl = "pkg:nuget/System.Text.Json@" + item.Version,
                    IsDirect = item.IsDirect,
                    SourcePath = item.Source
                })
            ]
        });
        _db.SaveChanges();
    }

    /// <summary>R14-2 (Wordmorrow, run 5096): the run rebuilt the released version, which does not pin the package, while the integration
    /// branch pins a fixed version: Aetheus does not tell the project to fix by hand what is already fixed.</summary>
    [Fact]
    public async Task AVulnerableVersionTheIntegrationBranchHasAlreadyMovedOff_IsNotToldAsToFixByHand()
    {
        SeedAdvisory(matchedAt: Now.UtcDateTime);
        SeedInventory(ProjectInventoryOrigin.Repository, "9.0.0", id: 801);

        await RunAsync(14, Line);

        Assert.Equal(0, PassRequests());
        Assert.Empty(Sent());
        // Judged again (nothing is remembered for a proved case), and still proved: the next run that reports it neither asks nor tells.
        await RunAsync(14, Line);
        Assert.Empty(Sent());
        Assert.Equal(0, PassRequests());
    }

    [Fact]
    public async Task AFixThatIsReallyMissingOnTheIntegrationBranch_KeepsTheNotice()
    {
        SeedAdvisory(matchedAt: Now.UtcDateTime);
        // The integration branch pins 8.0.3 (still affected, below the 8.0.5 fix, and not above the reported 8.0.4); the
        // released commit's inventory holds 9.0.0 but only the repository's own branch counts.
        SeedInventory(ProjectInventoryOrigin.Repository, "8.0.3", id: 801);
        SeedInventory(ProjectInventoryOrigin.ReleaseCommit, "9.0.0", id: 802);

        await RunAsync(14, Line);

        var (_, payload) = Assert.Single(Sent());
        Assert.Equal("NotInInventory", payload.GetProperty("Outcome").GetString());
    }

    [Fact]
    public async Task AnIntegrationVersionAboveTheReportedOneButBelowTheFix_KeepsTheNotice()
    {
        SeedAdvisory(matchedAt: Now.UtcDateTime);
        SeedInventory(ProjectInventoryOrigin.Repository, "8.0.4.1", id: 801);

        await RunAsync(14, Line);

        Assert.Single(Sent());
    }

    private const string TwoLines = """
        [{"type":"ECOSYSTEM","events":[{"introduced":"10.0.0"},{"fixed":"10.0.5"}]},
         {"type":"ECOSYSTEM","events":[{"introduced":"11.0.0"},{"fixed":"11.0.2"}]}]
        """;

    private const string LineTen = "  /src/App/App.csproj : warning NU1903: Package 'System.Text.Json' 10.0.3 has a known high severity vulnerability, https://github.com/advisories/GHSA-8g4q-xg66-9fp4";

    /// <summary>One advisory, two release lines fixed apart (10.0.5 and 11.0.2); <see cref="VulnerabilityAffectedPackage.FixedVersion"/> only
    /// keeps the last fix, so each package row is given as its ranges.</summary>
    private void SeedRangedAdvisory(params (string? Ranges, string? Fixed)[] packages)
    {
        _db.VulnerabilityAdvisories.Add(new VulnerabilityAdvisory
        {
            Id = 70,
            Source = "OSV",
            ExternalId = "GHSA-8g4q-xg66-9fp4",
            ModifiedAt = Now.UtcDateTime,
            MatchedModifiedAt = Now.UtcDateTime,
            AffectedPackages = [.. packages.Select(package => new VulnerabilityAffectedPackage
            {
                Ecosystem = "NuGet", PackageName = "system.text.json", RangesJson = package.Ranges, FixedVersion = package.Fixed
            })]
        });
        _db.SaveChanges();
    }

    /// <summary>R14-2 review: the fix that counts is the one of the range holding the reported version (10.0.5 for 10.0.3), not the first or
    /// last fix the advisory states (11.0.2), which 10.0.6 on the integration branch is below.</summary>
    [Fact]
    public async Task ATwoLineAdvisory_JudgesTheIntegrationBranchAgainstTheFixOfTheReportedVersionsLine()
    {
        SeedRangedAdvisory((TwoLines, "11.0.2"));
        SeedInventory(ProjectInventoryOrigin.Repository, "10.0.6", id: 801);

        await RunAsync(14, LineTen);

        Assert.Empty(Sent());
    }

    [Fact]
    public async Task ATwoLineAdvisory_TellsTheFixOfTheReportedVersionsLine_WhenTheIntegrationBranchLacksIt()
    {
        SeedRangedAdvisory((TwoLines, "11.0.2"));
        SeedInventory(ProjectInventoryOrigin.Repository, "10.0.4", id: 801);

        await RunAsync(14, LineTen);

        var (_, payload) = Assert.Single(Sent());
        Assert.Equal("10.0.5", payload.GetProperty("TargetVersion").GetString());
    }

    /// <summary>Two package rows whose ranges both hold the reported version with different fixes: which one applies cannot be said, so the
    /// notice stands, without a target version and without being silenced by an integration version above one of them.</summary>
    [Fact]
    public async Task AnAdvisoryWhoseRangesHoldTheReportedVersionWithTwoFixes_KeepsTheNotice()
    {
        SeedRangedAdvisory(
            ("""[{"type":"ECOSYSTEM","events":[{"introduced":"10.0.0"},{"fixed":"10.0.5"}]}]""", "10.0.5"),
            ("""[{"type":"ECOSYSTEM","events":[{"introduced":"0"},{"fixed":"10.0.8"}]}]""", "10.0.8"));
        SeedInventory(ProjectInventoryOrigin.Repository, "10.0.6", id: 801);

        await RunAsync(14, LineTen);

        var (_, payload) = Assert.Single(Sent());
        // No fix is named: the notice carries no target version.
        Assert.Equal(JsonValueKind.Null, payload.GetProperty("TargetVersion").ValueKind);
    }

    // ---- R14-2 verification: only a run off the integration branch, judged on every version the integration branch restores ------------

    private const string RangeTen = """[{"type":"ECOSYSTEM","events":[{"introduced":"0"},{"fixed":"10.0.5"}]}]""";

    /// <summary>CI on develop, central package management without transitive pinning: project A references 10.0.6 (inventoried), project B
    /// restores 10.0.3 through another package (not inventoried), and the audit reports 10.0.3. A run of the integration branch states
    /// what is really built there: the notice stays, whatever version the inventory holds.</summary>
    [Fact]
    public async Task AnIntegrationBranchRun_WithAFixedVersionElsewhereInItsInventory_KeepsTheNotice()
    {
        SeedRangedAdvisory((RangeTen, "10.0.5"));
        SeedRepositoryInventory(801, "develop", null, ("10.0.6", true, "src/A/A.csproj"));

        await RunOnAsync("develop", 11, LineTen);

        var (_, payload) = Assert.Single(Sent());
        Assert.Equal(("NotInInventory", "10.0.5"),
            (payload.GetProperty("Outcome").GetString(), payload.GetProperty("TargetVersion").GetString()));
    }

    /// <summary>Wordmorrow, run 5096: the QA run of the released version (main) reports what develop restores at a fixed version in every
    /// project, as their lock files state: nothing to fix by hand.</summary>
    [Fact]
    public async Task AV1Run_WhoseIntegrationLockFilesAllStateAFixedVersion_IsNotNotified()
    {
        SeedRangedAdvisory((RangeTen, "10.0.5"));
        SeedRepositoryInventory(801, "develop", null, ("10.0.6", false, "src/A/packages.lock.json"));

        await RunOnAsync("main", 14, LineTen);

        Assert.Empty(Sent());
        Assert.Equal(0, PassRequests());
    }

    /// <summary>R14-2 fifth verification (decision 2026-12-14): a central transitive pin states what a file names, never what a project
    /// restores (an import, a property, a project file of another kind may move it). Pinned at a fixed version, with or without lock files
    /// elsewhere, it never proves the fix: the notice is sent (until 5c4e0ba87 the pin silenced it).</summary>
    [Theory]
    [InlineData("no-lock-file:dotnet=2")]
    [InlineData(null)]
    public async Task AV1Run_WhoseIntegrationBranchOnlyPinsTheFixedVersionCentrally_KeepsTheNotice(string? reason)
    {
        SeedRangedAdvisory((RangeTen, "10.0.5"));
        SeedRepositoryInventory(801, "develop", reason, ("10.0.6", false, "Directory.Packages.props"));

        await RunOnAsync("main", 14, LineTen);

        Assert.Single(Sent());
    }

    [Fact]
    public async Task AV1Run_WhoseIntegrationInventoryHoldsOneFixedAndOneVulnerableVersion_KeepsTheNotice()
    {
        SeedRangedAdvisory((RangeTen, "10.0.5"));
        SeedRepositoryInventory(801, "develop", null, ("10.0.6", true, "src/A/packages.lock.json"), ("10.0.3", false, "src/B/packages.lock.json"));

        await RunOnAsync("main", 14, LineTen);

        Assert.Single(Sent());
    }

    /// <summary>Without lock files the inventory holds the versions the project files name, not those restored: a project that only gets
    /// the package through another one may still restore the vulnerable version, so a direct reference proves nothing for it.</summary>
    [Fact]
    public async Task AV1Run_WhoseIntegrationBranchOnlyNamesTheFixedVersionWithoutLockFiles_KeepsTheNotice()
    {
        SeedRangedAdvisory((RangeTen, "10.0.5"));
        SeedRepositoryInventory(801, "develop", "no-lock-file:dotnet=2", ("10.0.6", true, "src/A/A.csproj"));

        await RunOnAsync("main", 14, LineTen);

        Assert.Single(Sent());
    }

    /// <summary>The inventory read the repository's default branch main (the published version) while the project integrates on develop;
    /// the project names no integration branch; the run's branch is unknown: which inventory is the integration branch, or whether the run is
    /// on it, cannot be said, so the notice stays.</summary>
    [Theory]
    [InlineData("main", "develop", "main")]
    [InlineData("develop", null, "main")]
    [InlineData("develop", "develop", null)]
    public async Task AnIntegrationBranchThatCannotBeToldFromThePublishedOne_KeepsTheNotice(string inventoryRef, string? integrationBranch, string? runBranch)
    {
        (await _db.Projects.SingleAsync(project => project.Id == 3, Ct)).DefaultBranch = integrationBranch;
        await _db.SaveChangesAsync(Ct);
        SeedRangedAdvisory((RangeTen, "10.0.5"));
        SeedRepositoryInventory(801, inventoryRef, null, ("10.0.6", false, "src/App/packages.lock.json"));

        await RunOnAsync(runBranch, 14, LineTen);

        Assert.Single(Sent());
    }

    // ---- R14-2 second verification: nothing remembered for a proved case, one repository, the inventory of the branch as it is now --------

    /// <summary>A V-1 run proved fixed on develop must not hold back the notice of a later develop run that reports the same version (a
    /// regression on develop): the first version settled projectId|package|version forever and the develop run was never told.</summary>
    [Fact]
    public async Task AProvedV1Run_DoesNotSilenceALaterIntegrationBranchRun_ReportingTheSameVersion()
    {
        SeedRangedAdvisory((RangeTen, "10.0.5"));
        SeedRepositoryInventory(801, "develop", null, ("10.0.6", false, "src/App/packages.lock.json"));
        await RunOnAsync("main", 14, LineTen);
        Assert.Empty(Sent());

        await RunOnAsync("develop", 11, LineTen);

        var (_, payload) = Assert.Single(Sent());
        Assert.Equal(("NotInInventory", "10.0.3"), (payload.GetProperty("Outcome").GetString(), payload.GetProperty("FromVersion").GetString()));
    }

    /// <summary>A V-1 run proved fixed, then develop brings the vulnerable version back: the next V-1 run that reports it is judged again
    /// on the new inventory, and told.</summary>
    [Fact]
    public async Task AProvedV1Run_IsJudgedAgain_WhenTheIntegrationBranchBringsTheVulnerableVersionBack()
    {
        SeedRangedAdvisory((RangeTen, "10.0.5"));
        SeedRepositoryInventory(801, "develop", null, ("10.0.6", false, "src/App/packages.lock.json"));
        await RunOnAsync("main", 14, LineTen);
        Assert.Empty(Sent());

        var inventory = await _db.ProjectInventories.Include(row => row.Items).SingleAsync(row => row.Id == 801, Ct);
        inventory.Items[0].Version = "10.0.3";
        await _db.SaveChangesAsync(Ct);
        await RunOnAsync("main", 14, LineTen);

        Assert.Single(Sent());
    }

    /// <summary>The run names no repository and the project has two repository inventories, both fixed on develop: which repository the
    /// run built cannot be said, so the notice stays. Once the pipeline names its repository, only that repository's inventory counts.</summary>
    [Fact]
    public async Task ARunThatNamesNoRepository_OfAProjectWithTwoRepositoryInventories_KeepsTheNotice()
    {
        SeedRangedAdvisory((RangeTen, "10.0.5"));
        SeedInventory(ProjectInventoryOrigin.Repository, 801, repositoryId: 1, "develop", null, ("10.0.6", false, "src/App/packages.lock.json"));
        SeedInventory(ProjectInventoryOrigin.Repository, 802, repositoryId: 2, "develop", null, ("10.0.7", false, "src/App/packages.lock.json"));

        await RunOnAsync("main", 14, LineTen);

        Assert.Single(Sent());
    }

    [Fact]
    public async Task ARunThatNamesItsRepository_IsJudgedOnThatRepositorysInventoryAlone()
    {
        (await _db.Pipelines.SingleAsync(pipeline => pipeline.Id == 14, Ct)).SourceRepositoryId = 1;
        await _db.SaveChangesAsync(Ct);
        SeedRangedAdvisory((RangeTen, "10.0.5"));
        SeedInventory(ProjectInventoryOrigin.Repository, 801, repositoryId: 1, "develop", null, ("10.0.6", false, "src/App/packages.lock.json"));
        SeedInventory(ProjectInventoryOrigin.Repository, 802, repositoryId: 2, "develop", null, ("10.0.3", false, "src/App/packages.lock.json"));

        await RunOnAsync("main", 14, LineTen);

        Assert.Empty(Sent());
    }

    /// <summary>The inventory was read before the last push to develop (or develop cannot be read now): it may miss the version that push
    /// brought back, so the notice stays.</summary>
    [Theory]
    [InlineData("c0ffee0000000000000000000000000000000002")]
    [InlineData(null)]
    public async Task AnInventoryThatIsNotTheIntegrationBranchAsItIsNow_KeepsTheNotice(string? head)
    {
        SeedRangedAdvisory((RangeTen, "10.0.5"));
        SeedRepositoryInventory(801, "develop", null, ("10.0.6", false, "src/App/packages.lock.json"));
        MoveDevelopTo(head);

        await RunOnAsync("main", 14, LineTen);

        Assert.Single(Sent());
    }

    /// <summary>R14-2 fourth verification (H): the stored reason is cut at 1000 characters, in key order, so a doubt of .NET sorted after a
    /// long list of other gaps was simply gone and the proof read the cut reason as complete. The cut is now said, and refuses the proof.</summary>
    [Fact]
    public async Task AReasonCutToFitItsColumn_NeverHidesADotnetDoubt()
    {
        SeedRangedAdvisory((RangeTen, "10.0.5"));
        List<InventoryGap> gaps =
        [
            new(InventoryGapCodes.UnresolvedPackageName, "dotnet"),
            .. Enumerable.Range(0, 60).Select(index => new InventoryGap(InventoryGapCodes.NotRead, $"technology-with-a-long-name-{index:D2}"))
        ];
        var reason = InventoryBuilder.Empty([.. gaps]).Reason!;
        Assert.DoesNotContain(":dotnet", reason, StringComparison.Ordinal);
        SeedRepositoryInventory(801, "develop", reason, ("10.0.6", false, "src/App/packages.lock.json"));

        await RunOnAsync("main", 14, LineTen);

        Assert.Single(Sent());
    }

    /// <summary>R14-2 fifth verification: lock files prove only when nothing of .NET is missing (a project without its own lock file, an
    /// MSBuild file not read or importing from outside the repository, a package named by a property, an unpinned version) and no limit
    /// cut the read: any such gap keeps the notice, however fixed the lock files are.</summary>
    [Theory]
    [InlineData("no-lock-file:dotnet=1")]
    [InlineData("msbuild-file-not-read:dotnet=1")]
    [InlineData("unresolved-package-name:dotnet=1")]
    [InlineData("unpinned-version:dotnet=1")]
    [InlineData("file-limit=1")]
    [InlineData("lock-file-not-used:dotnet=1")]
    [InlineData("linked-content-not-read=1")]
    [InlineData("lock-file-path-set:dotnet=1")]
    [InlineData("incomplete-lock-file:dotnet=1")]
    [InlineData("package-download-not-locked:dotnet=1")]
    [InlineData("no-lock-file:javascript=1, reason-truncated=1")]
    public async Task AnyGapOfDotnetOrOfNoTechnology_KeepsTheNotice_BesideFixedLockFiles(string reason)
    {
        SeedRangedAdvisory((RangeTen, "10.0.5"));
        SeedRepositoryInventory(801, "develop", reason, ("10.0.6", false, "src/App/packages.lock.json"));

        await RunOnAsync("main", 14, LineTen);

        Assert.Single(Sent());
    }

    [Fact]
    public async Task AMatchedAdvisoryThePackageHasNoMatchFor_TellsWhatToPinByHand_Once()
    {
        // The watch matched the advisory and found nothing in the inventory: a transitive package without packages.lock.json.
        SeedAdvisory(matchedAt: Now.UtcDateTime);

        await RunAsync(11, Line);
        await RunAsync(14, Line);

        Assert.Equal(0, PassRequests());
        var (eventType, payload) = Assert.Single(Sent());
        Assert.Equal(NotificationEventTypes.DependencyUpdateManual, eventType);
        Assert.Equal("NotInInventory", payload.GetProperty("Outcome").GetString());
        Assert.Equal(("System.Text.Json", "8.0.4", "8.0.5", "GHSA-8g4q-xg66-9fp4"),
            (payload.GetProperty("PackageName").GetString(), payload.GetProperty("FromVersion").GetString(),
             payload.GetProperty("TargetVersion").GetString(), payload.GetProperty("Advisory").GetString()));
        var instruction = payload.GetProperty("Instruction").GetString();
        Assert.Contains("<PackageVersion Include=\"System.Text.Json\" Version=\"8.0.5\" />", instruction, StringComparison.Ordinal);
        Assert.Contains("<CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>", instruction, StringComparison.Ordinal);
        Assert.Contains("<PackageReference Include=\"System.Text.Json\" Version=\"8.0.5\" />", instruction, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APassTheFeedServiceCannotTake_IsAskedAgainAtTheNextRun_AndAnAcceptedOneOnlyAfterTheWait()
    {
        _feeds.RequestAsync(Arg.Any<CancellationToken>()).Returns(VulnerabilityPassRequestOutcome.NotRunning, VulnerabilityPassRequestOutcome.Requested);

        await RunAsync(11, Line);
        await RunAsync(14, Line);
        await RunAsync(11, Line);
        Assert.Equal(2, PassRequests());

        // The advisory may reach the feed later the same day: a package still unknown is asked for again once the wait is over.
        _clock.Advance(NuGetAuditTriggerMemory.RetryAfter + TimeSpan.FromMinutes(1));
        await RunAsync(11, Line);
        Assert.Equal(3, PassRequests());
    }

    [Fact]
    public async Task AuditPasses_AreAtMostOnePerHour_WhateverRunAsks_AndAPackageReportedMeanwhileGoesWithTheNextPass()
    {
        // Any commit can write such a line in its log, and a feed pass is a global one.
        const string other = "  /src/App/App.csproj : warning NU1902: Package 'Bcl.Cryptography' 10.0.2 has a known moderate severity vulnerability";
        await RunAsync(11, Line);
        await RunAsync(14, other);
        Assert.Equal(1, PassRequests());

        // The package that waited needs no new warning: the first run completed after the interval asks for it.
        _clock.Advance(NuGetAuditTriggerMemory.PassInterval + TimeSpan.FromMinutes(1));
        await RunAsync(15);
        Assert.Equal(2, PassRequests());

        _clock.Advance(NuGetAuditTriggerMemory.PassInterval + TimeSpan.FromMinutes(1));
        await RunAsync(15);
        Assert.Equal(2, PassRequests());
    }

    // ---- the memory ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AFullMemory_LetsGoOfTheEntriesWhoseWaitIsOver_NeverOfASettledOne()
    {
        var memory = new NuGetAuditTriggerMemory(_clock);
        memory.Settle("settled");
        for (var i = 1; i < NuGetAuditTriggerMemory.Capacity; i++) Assert.True(memory.TryClaim($"k{i}"));
        _clock.Advance(NuGetAuditTriggerMemory.RetryAfter + TimeSpan.FromMinutes(1));

        Assert.True(memory.TryClaim("new"));

        Assert.False(memory.TryClaim("settled"));
    }

    [Fact]
    public void AFullMemoryOfLiveEntries_LetsGoOfTheOldestOnly()
    {
        var memory = new NuGetAuditTriggerMemory(_clock);
        for (var i = 0; i < NuGetAuditTriggerMemory.Capacity; i++) memory.Settle($"k{i}");

        Assert.True(memory.TryClaim("new"));

        Assert.True(memory.TryClaim("k0"));
        Assert.False(memory.TryClaim($"k{NuGetAuditTriggerMemory.Capacity - 1}"));
        Assert.False(memory.TryClaim("new"));
    }

    // ---- the completion handler ---------------------------------------------------------------------------------------------------

    /// <summary>The handler that runs inline in the completion: the work it queued, captured instead of drained by the hosted service.</summary>
    private (NuGetAuditTriggerHandler Handler, List<Func<IServiceProvider, CancellationToken, Task>> Queued) Handler()
    {
        var queued = new List<Func<IServiceProvider, CancellationToken, Task>>();
        var queue = Substitute.For<IBackgroundTaskQueue>();
        queue.When(q => q.Enqueue(Arg.Any<Func<IServiceProvider, CancellationToken, Task>>()))
            .Do(call => queued.Add(call.Arg<Func<IServiceProvider, CancellationToken, Task>>()));
        return (new NuGetAuditTriggerHandler(queue, _memory), queued);
    }

    [Fact]
    public async Task TheCompletionHandler_OnlyQueuesTheTrigger_WhichRequestsThePassInItsOwnScope()
    {
        var runId = await SeedRunAsync(11, [Line], "develop");
        var (handler, queued) = Handler();

        await handler.HandleAsync(new PipelineRunCompletedEvent(runId, PipelineStatus.Success, new CompletedRunScope(11, 3, "develop")), Ct);

        // Nothing is read nor requested inline: the completion goes on while the trigger waits on the queue.
        Assert.Equal(0, PassRequests());
        var work = Assert.Single(queued);
        await using var services = new ServiceCollection().AddSingleton(Trigger()).BuildServiceProvider();
        await work(services, Ct);
        Assert.Equal(1, PassRequests());
    }

    [Fact]
    public async Task ARunWithNoProject_IsNotQueued_UnlessPackagesWaitForTheNextPass()
    {
        var (handler, queued) = Handler();
        var noProject = new PipelineRunCompletedEvent(500, PipelineStatus.Success, new CompletedRunScope(40, null, null));

        await handler.HandleAsync(noProject, Ct);
        Assert.Empty(queued);

        _memory.Defer(["3|system.text.json|8.0.4"]);
        await handler.HandleAsync(noProject, Ct);
        Assert.Single(queued);
    }
}
