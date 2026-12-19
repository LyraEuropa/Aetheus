// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Components.Git;
using Aetheus.Back.Components.Inventory;
using Aetheus.Back.Components.VulnerabilityWatch;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Aetheus.Shared.Components.Analysis;
using Aetheus.Shared.Components.Git;
using Aetheus.Shared.Components.Pipelines;
using Aetheus.Shared.Components.Projects;
using Aetheus.Shared.Components.VulnerabilityWatch;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// User decision 2026-12-13: a project that is not deployed is watched, and graded, on its latest candidate, not on the
/// inventory of its last release. Everything goes through the real inventory service over real bare Git repositories,
/// the real matching (orphan closure included) and the real CVE watch publisher on PostgreSQL; the grade counts the
/// open findings these tests read. What this does not prove: the agent reporting the server images (rows are seeded as
/// the heartbeat writes them) and the daily pass that runs the refresh in production.
/// </summary>
public sealed class ProjectInventoryDeploymentStateIntegrationTests(PostgresFixture fixture) : RelationalTestBase(fixture), IDisposable
{
    private const string Lock = """{"version":2,"dependencies":{"net10.0":{"Serilog":{"type":"Direct","resolved":"4.0.0"}}}}""";
    private const string Fixed = "4.1.0";

    private readonly string _root = Directory.CreateTempSubdirectory("inventory-state-").FullName;
    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
    private readonly GitLightCliService _cli = NewCli();
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        // git writes read-only object files, which a recursive delete refuses on Windows.
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private static GitLightCliService NewCli()
    {
        var runner = new GitProcessRunner(NullLogger<GitProcessRunner>.Instance);
        return new GitLightCliService(
            runner, new GitLightCliWriter(runner, NullLogger<GitLightCliWriter>.Instance),
            NullLogger<GitLightCliService>.Instance, TimeProvider.System);
    }

    private string DiskPath(int projectId) => Path.Combine(_root, projectId.ToString(), "app.git");

    private static string LockAt(string version) => Lock.Replace("4.0.0", version, StringComparison.Ordinal);

    /// <summary>One whole pass for the project: inventory read, matching (orphans closed), then the watch's publication.</summary>
    private async Task PassAsync(int projectId)
    {
        await using (var db = NewContext())
        {
            var git = Substitute.For<IGitLightService>();
            git.ResolveDiskPath(Arg.Any<int>(), Arg.Any<string>()).Returns(call => DiskPath(call.ArgAt<int>(0)));
            var options = Options.Create(new VulnerabilityWatchOptions());
            var reader = new RepositoryInventoryReader(
                new GitProjectSourceReader(new GitLightRepository(db), _cli, git), options, NullLogger<RepositoryInventoryReader>.Instance);
            var matching = new VulnerabilityMatchService(new VulnerabilityMatchRepository(db), _clock, NullLogger<VulnerabilityMatchService>.Instance);
            await new ProjectInventoryService(
                new ProjectInventoryRepository(db), reader, new ProjectInventoryGate(), matching, options, _clock,
                NullLogger<ProjectInventoryService>.Instance).RefreshProjectAsync(projectId, Ct);
        }

        await using var publishing = NewContext();
        await new CveWatchReportPublisher(
            new AnalysisRepository(publishing), new CveWatchReportRepository(publishing), new DbTransactionScope(publishing), _clock,
            Options.Create(new AnalysisPlatformOptions())).PublishProjectAsync(projectId, Ct);
        _clock.Advance(TimeSpan.FromHours(1));
    }

    private async Task<(int OrganizationId, int ProjectId)> SeedProjectAsync(string name)
    {
        await using var db = NewContext();
        var organization = new Organization { Name = name, Slug = name.ToLowerInvariant(), Description = "d" };
        db.Organizations.Add(organization);
        await db.SaveChangesAsync(Ct);
        var project = new Project { Name = name, Description = "d", OrganizationId = organization.Id };
        db.Projects.Add(project);
        await db.SaveChangesAsync(Ct);
        var diskPath = DiskPath(project.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(diskPath)!);
        await _cli.InitBareRepoAsync(diskPath, "develop", Ct);
        db.GitInternalRepos.Add(new GitInternalRepo { ProjectId = project.Id, Name = "app", Slug = "app", DefaultBranch = "develop", IsEmpty = false });
        db.VulnerabilityAdvisories.Add(Advisory());
        await db.SaveChangesAsync(Ct);
        return (organization.Id, project.Id);
    }

    /// <summary>Serilog below 4.1.0 is affected, rated High, as the .NET advisories that graded Lexaidos D.</summary>
    private static VulnerabilityAdvisory Advisory()
    {
        var advisory = new VulnerabilityAdvisory
        {
            Source = "GHSA",
            ExternalId = "GHSA-serilog",
            PrimaryCveId = "CVE-2099-4242",
            Severity = AnalysisSeverity.High,
            ModifiedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            AffectedPackages =
            [
                new VulnerabilityAffectedPackage
                {
                    Ecosystem = "NuGet",
                    PackageName = "serilog",
                    RangesJson = """[{"type":"ECOSYSTEM","events":[{"introduced":"0"},{"fixed":"4.1.0"}]}]""",
                    FixedVersion = Fixed
                }
            ]
        };
        advisory.MatchedModifiedAt = advisory.ModifiedAt;
        return advisory;
    }

    private async Task<string> CommitAsync(int projectId, string serilogVersion)
    {
        var (success, sha, error) = await _cli.CommitFileAsync(
            DiskPath(projectId), "develop", "packages.lock.json", LockAt(serilogVersion), "chore: serilog " + serilogVersion,
            "Test", "test@example.test", Ct);
        Assert.True(success, error);
        return sha!;
    }

    private async Task SeedReleaseAsync(int projectId, string commit, ReleaseStatus status)
    {
        await using var db = NewContext();
        db.Releases.Add(new Release
        {
            ProjectId = projectId,
            Version = "1.0",
            CommitHash = commit,
            Status = status,
            PublishedAt = _clock.GetUtcNow().UtcDateTime.AddDays(-1)
        });
        await db.SaveChangesAsync(Ct);
    }

    private async Task SetReleaseStatusAsync(int projectId, ReleaseStatus status)
    {
        await using var db = NewContext();
        var release = await db.Releases.SingleAsync(row => row.ProjectId == projectId, Ct);
        release.Status = status;
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>The candidate pipeline as the setup wizard registers it (template <c>application-candidate</c>), one run at
    /// <paramref name="commit"/>; a CI run on another commit stands beside it and must never be taken for the candidate.</summary>
    private async Task SeedCandidateRunAsync(int projectId, string commit, PipelineStatus status, string? ciCommit = null)
    {
        await using var db = NewContext();
        var candidate = new Pipeline
        {
            Name = "app-candidate",
            ProjectId = projectId,
            YamlDefinition = "name: c\ntrigger: manual\nstages: []",
            TemplateReferenceName = DeliveryTemplateNames.Candidate
        };
        var ci = new Pipeline
        {
            Name = "app-ci",
            ProjectId = projectId,
            YamlDefinition = "name: ci\ntrigger: manual\nstages: []",
            TemplateReferenceName = DeliveryTemplateNames.Ci
        };
        db.Pipelines.AddRange(candidate, ci);
        await db.SaveChangesAsync(Ct);
        var now = _clock.GetUtcNow().UtcDateTime;
        db.PipelineRuns.Add(new PipelineRun
        {
            PipelineId = candidate.Id,
            Status = status,
            StartedAt = now.AddHours(-2),
            BranchName = "develop",
            CommitHash = commit,
            BuildNumber = 1
        });
        if (ciCommit is not null)
            db.PipelineRuns.Add(new PipelineRun
            {
                PipelineId = ci.Id,
                Status = PipelineStatus.Success,
                StartedAt = now.AddHours(-1),
                BranchName = "develop",
                CommitHash = ciCommit,
                BuildNumber = 1
            });
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>A server linked to this project alone that lists one image: what the heartbeat writes for a running app.</summary>
    private async Task SeedOwnServerImageAsync(int organizationId, int projectId, string repository, string tag)
    {
        await using var db = NewContext();
        var server = new Server { Name = $"srv-{projectId}", Hostname = $"srv-{projectId}", OrganizationId = organizationId };
        db.Servers.Add(server);
        await db.SaveChangesAsync(Ct);
        var now = _clock.GetUtcNow().UtcDateTime;
        db.DockerImages.Add(new DockerImage
        {
            ServerId = server.Id,
            ImageId = $"sha256:{projectId}",
            Repository = repository,
            Tag = tag,
            Size = "1MB",
            Created = now,
            LastUpdated = now
        });
        db.ProjectServers.Add(new ProjectServer
        {
            ProjectId = projectId,
            ServerId = server.Id,
            Type = ProjectServerType.AgentServer,
            DisplayName = "prod",
            Host = "host"
        });
        await db.SaveChangesAsync(Ct);
    }

    private async Task<List<ProjectInventory>> InventoriesAsync(int projectId)
    {
        await using var db = NewContext();
        return await db.ProjectInventories.AsNoTracking().Include(inventory => inventory.Items)
            .Where(inventory => inventory.ProjectId == projectId).ToListAsync(Ct);
    }

    /// <summary>The open findings of the CVE watch: the ones the grade counts (open, branchless occurrence).</summary>
    private async Task<List<AnalysisFinding>> OpenWatchFindingsAsync(int projectId)
    {
        await using var db = NewContext();
        return await db.AnalysisFindings.AsNoTracking()
            .Where(finding => finding.ProjectId == projectId && finding.Status == AnalysisFindingStatus.Open
                && finding.Occurrences.Any(occurrence => occurrence.ScannerKey == CveWatchFindings.ScannerKey))
            .ToListAsync(Ct);
    }

    [Fact]
    public async Task AProjectNotDeployed_IsWatchedOnItsLatestCandidate_AndTheFindingsOfItsReleaseAloneAreClosed()
    {
        await ResetAndMigrateAsync();
        var (_, projectId) = await SeedProjectAsync("Undeployed");
        var released = await CommitAsync(projectId, "4.0.0");
        var head = await CommitAsync(projectId, Fixed);
        await SeedReleaseAsync(projectId, released, ReleaseStatus.Deployed);
        // The latest candidate failed (its QA, as Lexaidos's did): it is still the latest statement of what would ship.
        await SeedCandidateRunAsync(projectId, head, PipelineStatus.Failed);

        // While the release is deployed, its old Serilog runs in production: the watch reports it, as before.
        await PassAsync(projectId);
        Assert.Single(await OpenWatchFindingsAsync(projectId));

        // The project is no longer deployed (only a published release, never deployed): the release inventory goes, the
        // candidate is the branch head, already read as the repository, and the finding that only the release held is closed.
        await SetReleaseStatusAsync(projectId, ReleaseStatus.Published);
        await PassAsync(projectId);

        var rows = await InventoriesAsync(projectId);
        Assert.DoesNotContain(rows, row => row.Origin == ProjectInventoryOrigin.ReleaseCommit);
        Assert.Contains(rows.Single(row => row.Origin == ProjectInventoryOrigin.Repository).Items, item => item is { PackageName: "serilog", Version: Fixed });
        Assert.Empty(await OpenWatchFindingsAsync(projectId));
        await using var db = NewContext();
        Assert.All(await db.VulnerabilityMatches.AsNoTracking().Where(match => match.ProjectId == projectId).ToListAsync(Ct),
            match => Assert.NotNull(match.ClosedAt));
    }

    [Fact]
    public async Task ACandidateBehindTheBranchHead_IsReadApart_AndWhatItShipsIsWhatCounts()
    {
        await ResetAndMigrateAsync();
        var (_, projectId) = await SeedProjectAsync("Behind");
        var released = await CommitAsync(projectId, "3.0.0");
        var candidate = await CommitAsync(projectId, "4.0.0");
        var head = await CommitAsync(projectId, Fixed);
        await SeedReleaseAsync(projectId, released, ReleaseStatus.Published);
        // The CI ran later on the head: it is not the candidate.
        await SeedCandidateRunAsync(projectId, candidate, PipelineStatus.Success, ciCommit: head);

        await PassAsync(projectId);

        var rows = await InventoriesAsync(projectId);
        Assert.DoesNotContain(rows, row => row.Origin == ProjectInventoryOrigin.ReleaseCommit);
        var read = rows.Single(row => row.Origin == ProjectInventoryOrigin.Candidate);
        Assert.Equal(candidate, read.CommitSha);
        Assert.Contains(read.Items, item => item is { PackageName: "serilog", Version: "4.0.0" });
        var finding = Assert.Single(await OpenWatchFindingsAsync(projectId));
        await using var db = NewContext();
        var open = await db.VulnerabilityMatches.AsNoTracking()
            .Where(match => match.ProjectId == projectId && match.ClosedAt == null).ToListAsync(Ct);
        Assert.Equal(["4.0.0"], open.Select(match => match.Version));
        Assert.Equal("CVE-2099-4242", finding.RuleId);
    }

    [Fact]
    public async Task ADeployedProject_KeepsItsDeployedRelease_WhateverItsCandidateSays()
    {
        await ResetAndMigrateAsync();
        var (_, projectId) = await SeedProjectAsync("Deployed");
        var deployed = await CommitAsync(projectId, "4.0.0");
        var head = await CommitAsync(projectId, Fixed);
        await SeedReleaseAsync(projectId, deployed, ReleaseStatus.Deployed);
        await SeedCandidateRunAsync(projectId, head, PipelineStatus.Success);

        await PassAsync(projectId);

        var rows = await InventoriesAsync(projectId);
        var release = rows.Single(row => row.Origin == ProjectInventoryOrigin.ReleaseCommit);
        Assert.Equal(deployed, release.CommitSha);
        Assert.Contains(release.Items, item => item is { PackageName: "serilog", Version: "4.0.0" });
        Assert.DoesNotContain(rows, row => row.Origin == ProjectInventoryOrigin.Candidate);
        Assert.Single(await OpenWatchFindingsAsync(projectId));
    }

    /// <summary>Guard rail of the decision: images a server of the project lists are real exposure. The project keeps its
    /// Server findings and the release it last published stays read, whatever the deployed flag says.</summary>
    [Fact]
    public async Task AProjectNotDeployedButRunningOnItsServer_StillCountsWhatRuns()
    {
        await ResetAndMigrateAsync();
        var (organizationId, projectId) = await SeedProjectAsync("Running");
        var released = await CommitAsync(projectId, "4.0.0");
        var head = await CommitAsync(projectId, Fixed);
        await SeedReleaseAsync(projectId, released, ReleaseStatus.Published);
        await SeedCandidateRunAsync(projectId, head, PipelineStatus.Success);
        await SeedOwnServerImageAsync(organizationId, projectId, "docker.io/library/node", "20.5.0-alpine");
        await using (var db = NewContext())
        {
            var repository = new VulnerabilityFeedRepository(db);
            var record = RuntimeAdvisoryFactory.Create(
                RuntimeProducts.Node, "NODEJS-SECURITY-20", null, [], "Node.js 20: security release",
                (RuntimeAdvisoryFactory.Day(new DateOnly(2026, 10, 1)), RuntimeAdvisoryFactory.Day(new DateOnly(2026, 10, 1))),
                [new RuntimeRange("20.0.0-alpha", "20.20.2")]);
            await repository.ApplyBatchAsync([record], await repository.GetOrCreateStateAsync("runtime:nodejs", Ct), Ct);
        }

        await PassAsync(projectId);

        var rows = await InventoriesAsync(projectId);
        Assert.Contains(rows.Single(row => row.Origin == ProjectInventoryOrigin.Server).Items, item => item is { PackageName: "node", Version: "20.5.0-alpine" });
        Assert.Equal(released, rows.Single(row => row.Origin == ProjectInventoryOrigin.ReleaseCommit).CommitSha);
        Assert.Equal(
            ["CVE-2099-4242", "NODEJS-SECURITY-20"],
            (await OpenWatchFindingsAsync(projectId)).Select(finding => finding.RuleId).Order(StringComparer.Ordinal));
    }
}
