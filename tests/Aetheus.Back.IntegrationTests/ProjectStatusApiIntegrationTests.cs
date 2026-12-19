// SPDX-License-Identifier: EUPL-1.2
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Components.Projects;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.VulnerabilityWatch;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// The read-only project status API through the real HTTP pipeline and PostgreSQL: a read-only personal access token
/// of a user who may read one project reads both GETs for that project only (404 for the other, as for a missing one),
/// the seeded deployment, runs, findings and CVE come back composed, and the list costs the same number of SQL
/// commands for one project as for two.
/// </summary>
public sealed class ProjectStatusApiIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private sealed record Seeded(int Readable, int Other, int CiRun, int ChildRun, int DeployRun);

    [Fact]
    public async Task AReadOnlyPat_ReadsTheStatusOfTheProjectsItsOwnerMayRead_AndNothingElse()
    {
        var ct = TestContext.Current.CancellationToken;
        await fixture.ResetAsync();
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var seeded = await SeedAsync(factory.Services, ct);
        var (_, username) = await IntegrationUsers.CreateAsync(factory.Services, "status-reader",
            [new IntegrationUsers.Grant(ResourceType.Project, seeded.Readable, Permission.Read)]);
        using var jwt = await IntegrationUsers.LoginClientAsync(factory, username);
        var created = await jwt.PostAsJsonAsync("/api/personal-access-tokens",
            new CreatePersonalAccessTokenRequest { Name = "mcp-status", Scope = PatScope.ReadOnly, ExpirationDays = 30 }, ct);
        created.EnsureSuccessStatusCode();
        var pat = (await created.Content.ReadFromJsonAsync<CreatedPersonalAccessTokenDto>(IntegrationJsonOptions.Default, ct))!.PlaintextToken;
        using var client = factory.CreateClient();
        IntegrationAuth.SetBearer(client, pat);

        var list = await client.GetFromJsonAsync<List<ProjectStatusSnapshotDto>>("/api/projects/status?runs=2", IntegrationJsonOptions.Default, ct);
        var status = Assert.Single(list!);
        Assert.Equal(seeded.Readable, status.Id);
        Assert.Equal("https://git.example.com/org/status.git", status.RepositoryUrl); // the user information is gone

        // ?runs=2: the two newest runs, the child run named as started by another run.
        Assert.Equal([seeded.DeployRun, seeded.ChildRun], status.RecentRuns.Select(run => run.RunId));
        Assert.Equal(PipelineTriggerType.Downstream, status.RecentRuns[1].Trigger);
        Assert.Null(status.RecentRuns[0].Trigger);

        Assert.Equal(seeded.DeployRun, status.LastDeployment!.RunId);
        Assert.Equal("deploy", status.LastDeployment.PipelineName);
        Assert.Equal(PipelineStatus.Success, status.LastDeployment.Status);
        Assert.Equal("1.5.26", status.LastDeployment.Version);
        Assert.Equal(new string('c', 40), status.LastDeployment.CommitSha);

        Assert.Equal(1, status.Findings!.Critical);
        Assert.Equal(0, status.Findings.High); // the resolved finding is not open

        Assert.Equal(2, status.Vulnerabilities!.Total); // the closed match does not count
        Assert.Equal(1, status.Vulnerabilities.Critical);
        Assert.Equal(1, status.Vulnerabilities.High);
        Assert.Equal(["GHSA-status-crit", "GHSA-status-high"], status.Vulnerabilities.Top.Select(item => item.Id));
        Assert.Null(status.Vulnerabilities.Top[0].FixedVersion);
        Assert.Equal("1.2.6", status.Vulnerabilities.Top[1].FixedVersion);

        var one = await client.GetFromJsonAsync<ProjectStatusSnapshotDto>($"/api/projects/{seeded.Readable}/status", IntegrationJsonOptions.Default, ct);
        Assert.Equal(seeded.Readable, one!.Id);
        Assert.Equal(3, one.RecentRuns.Count); // default 10, the project has three runs

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/projects/{seeded.Other}/status", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/projects/2147483647/status", ct)).StatusCode);
        // The token stays read-only: a mutation of the same project is refused by the scope middleware.
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"/api/projects/{seeded.Readable}", ct)).StatusCode);
    }

    [Fact]
    public async Task TheStatusOfSeveralProjects_CostsTheSameSqlCommandsAsOne()
    {
        var ct = TestContext.Current.CancellationToken;
        await fixture.ResetAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(fixture.ConnectionString).Options;
        Seeded seeded;
        await using (var db = new AppDbContext(options))
            seeded = await SeedAsync(db, ct);

        var one = await CountCommandsAsync([seeded.Readable], ct);
        var two = await CountCommandsAsync([seeded.Readable, seeded.Other], ct);

        Assert.Equal(one, two);
        // Four status reads (projects with their finding counts, recent runs, deployed releases, CVE) and the four
        // commands the analysis grade reader sends for this data (measured: 8 for one project and for two).
        Assert.InRange(two, 1, 8);
    }

    private async Task<int> CountCommandsAsync(IReadOnlyCollection<int> projectIds, CancellationToken ct)
    {
        var counter = new CommandCounter();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(fixture.ConnectionString)
            .AddInterceptors(counter)
            .Options;
        await using var db = new AppDbContext(options);
        var service = new ProjectStatusService(
            new ProjectStatusRepository(db), new ProjectAnalysisGradeRepository(db), TimeProvider.System);
        var statuses = await service.GetStatusesAsync(projectIds, null, ct);
        Assert.Equal(projectIds.Count, statuses.Count);
        return counter.Count;
    }

    private static async Task<Seeded> SeedAsync(IServiceProvider services, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        return await SeedAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), ct);
    }

    /// <summary>One project with runs, a deployed release, findings and CVE, and a second project in another
    /// organization with a run of its own.</summary>
    private static async Task<Seeded> SeedAsync(AppDbContext db, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var organization = await db.Organizations.SingleOrDefaultAsync(org => org.Slug == IntegrationUsers.DefaultOrganizationSlug, ct)
            ?? new Organization { Name = "Aetheus", Slug = IntegrationUsers.DefaultOrganizationSlug };
        var otherOrganization = new Organization { Name = $"other-{Guid.NewGuid():N}", Slug = $"o{Guid.NewGuid():N}"[..12] };
        if (organization.Id == 0) db.Organizations.Add(organization);
        db.Organizations.Add(otherOrganization);
        await db.SaveChangesAsync(ct);

        var readable = new Project
        {
            Name = "Status A",
            OrganizationId = organization.Id,
            RepositoryUrl = "https://deploy:tok3n@git.example.com/org/status.git"
        };
        var other = new Project { Name = "Status B", OrganizationId = otherOrganization.Id };
        db.Projects.AddRange(readable, other);
        await db.SaveChangesAsync(ct);

        var ci = new Pipeline { ProjectId = readable.Id, Name = "ci", YamlDefinition = "name: ci\nstages: []" };
        var deploy = new Pipeline { ProjectId = readable.Id, Name = "deploy", YamlDefinition = "name: deploy\nstages: []" };
        var otherCi = new Pipeline { ProjectId = other.Id, Name = "ci", YamlDefinition = "name: ci\nstages: []" };
        db.Pipelines.AddRange(ci, deploy, otherCi);
        await db.SaveChangesAsync(ct);

        var ciRun = new PipelineRun
        {
            PipelineId = ci.Id,
            Status = PipelineStatus.Success,
            StartedAt = now.AddMinutes(-30),
            CompletedAt = now.AddMinutes(-25),
            CommitHash = new string('a', 40),
            BuildNumber = 1,
            ReleaseSeries = "1.5",
            ReleaseNumber = 26
        };
        var childRun = new PipelineRun
        {
            PipelineId = ci.Id,
            Status = PipelineStatus.Failed,
            StartedAt = now.AddMinutes(-20),
            CompletedAt = now.AddMinutes(-19),
            BuildNumber = 2
        };
        var deployRun = new PipelineRun
        {
            PipelineId = deploy.Id,
            Status = PipelineStatus.Success,
            StartedAt = now.AddMinutes(-10),
            CompletedAt = now.AddMinutes(-5),
            CommitHash = new string('b', 40),
            BuildNumber = 1
        };
        var otherRun = new PipelineRun { PipelineId = otherCi.Id, Status = PipelineStatus.Running, StartedAt = now, BuildNumber = 1 };
        db.PipelineRuns.AddRange(ciRun, childRun, deployRun, otherRun);
        await db.SaveChangesAsync(ct);

        db.PipelineStepRuns.Add(new PipelineStepRun
        {
            PipelineRunId = ciRun.Id,
            StageName = "chain",
            StepName = "child",
            TriggeredRunId = childRun.Id,
            Status = TaskExecutionStatus.Success
        });
        db.Releases.Add(new Release
        {
            ProjectId = readable.Id,
            Version = "1.0.7",
            BranchName = "main",
            Status = ReleaseStatus.Deployed,
            DetectedAt = now.AddMinutes(-25),
            PublishedAt = now.AddMinutes(-25),
            PipelineRunId = deployRun.Id,
            CreatedByPipelineRunId = ciRun.Id,
            CommitHash = new string('c', 40),
            BuildNumber = 1
        });
        db.AnalysisReports.Add(new AnalysisReport
        {
            OrganizationId = organization.Id,
            ProjectId = readable.Id,
            BranchName = "main",
            ScannerKey = "opengrep",
            ScannerName = "OpenGrep",
            ScannerVersion = "1.0",
            Category = AnalysisCategory.Sast,
            Status = AnalysisReportStatus.Passed,
            Format = AnalysisReportFormat.Sarif,
            ContentHash = new string('d', 64),
            StartedAt = now.AddMinutes(-3),
            CompletedAt = now.AddMinutes(-2),
            CreatedAt = now.AddMinutes(-2)
        });
        db.AnalysisFindings.AddRange(
            Finding(organization.Id, readable.Id, 'e', AnalysisSeverity.Critical, AnalysisFindingStatus.Open, now),
            Finding(organization.Id, readable.Id, 'f', AnalysisSeverity.High, AnalysisFindingStatus.Fixed, now));
        db.ProjectInventories.Add(new ProjectInventory
        {
            OrganizationId = organization.Id,
            ProjectId = readable.Id,
            Origin = ProjectInventoryOrigin.Sbom,
            ReadAt = now.AddHours(-1),
            ChangedAt = now.AddHours(-1)
        });
        var critical = Advisory("GHSA-status-crit", AnalysisSeverity.Critical, now);
        var high = Advisory("GHSA-status-high", AnalysisSeverity.High, now);
        var low = Advisory("GHSA-status-low", AnalysisSeverity.Low, now);
        db.VulnerabilityAdvisories.AddRange(critical, high, low);
        await db.SaveChangesAsync(ct);

        db.VulnerabilityMatches.AddRange(
            Match(organization.Id, readable.Id, high.Id, "minimist", "1.2.6", null, now),
            Match(organization.Id, readable.Id, critical.Id, "lodash", null, null, now),
            Match(organization.Id, readable.Id, low.Id, "left-pad", null, now.AddMinutes(-1), now));
        await db.SaveChangesAsync(ct);
        return new Seeded(readable.Id, other.Id, ciRun.Id, childRun.Id, deployRun.Id);
    }

    private static AnalysisFinding Finding(
        int organizationId, int projectId, char fingerprint, AnalysisSeverity severity, AnalysisFindingStatus status, DateTime now) => new()
        {
            OrganizationId = organizationId,
            ProjectId = projectId,
            Fingerprint = new string(fingerprint, 64),
            RuleId = "status.rule",
            Category = AnalysisCategory.Sast,
            Severity = severity,
            Confidence = AnalysisConfidence.High,
            Title = "Finding",
            Message = "Finding",
            Status = status,
            FirstSeenAt = now.AddMinutes(-2),
            LastSeenAt = now,
            CreatedAt = now.AddMinutes(-2),
            UpdatedAt = now
        };

    private static VulnerabilityAdvisory Advisory(string id, AnalysisSeverity severity, DateTime now) => new()
    {
        Source = "osv",
        ExternalId = id,
        Severity = severity,
        SeverityPublished = true,
        ModifiedAt = now.AddDays(-1)
    };

    private static VulnerabilityMatch Match(
        int organizationId, int projectId, int advisoryId, string package, string? fixedVersion, DateTime? closedAt, DateTime now) => new()
        {
            OrganizationId = organizationId,
            ProjectId = projectId,
            AdvisoryId = advisoryId,
            Ecosystem = "npm",
            PackageName = package,
            Version = "1.0.0",
            Status = VulnerabilityMatchStatus.Affected,
            FixedVersion = fixedVersion,
            FirstMatchedAt = now.AddHours(-1),
            ClosedAt = closedAt
        };

    private sealed class CommandCounter : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
