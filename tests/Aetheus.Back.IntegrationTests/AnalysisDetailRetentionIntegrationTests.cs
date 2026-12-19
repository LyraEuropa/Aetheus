// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Back.IntegrationTests;

/// <summary>On PostgreSQL, expired report detail is purged while totals, grades, current reports
/// and artifact-retained release evidence remain. Release retention resolves by run or commit when
/// the run is absent. The selection runs in short bounded statements and keeps exactly what the former
/// single query (which timed out in production) kept.</summary>
public sealed class AnalysisDetailRetentionIntegrationTests(PostgresFixture fixture) : RelationalTestBase(fixture)
{
    private static readonly DateTime Now = new(2026, 10, 4, 12, 0, 0, DateTimeKind.Utc);
    private const int OldDetailRows = 12_000; // more than two batches of 5,000

    [Fact]
    public async Task OldDetailIsPurgedInBatches_TotalsGradesAndRetainedReleasesStay()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        var seed = await SeedAsync(ct);

        AnalysisDetailPurgeResult result;
        await using (var db = NewContext())
        {
            var service = new AnalysisDetailRetentionService(
                new AnalysisDetailRetentionRepository(db),
                NullLogger<AnalysisDetailRetentionService>.Instance);
            result = await service.PurgeAsync(Now, ct);
        }

        await using var check = NewContext();
        // The old report and the expired release's report, purged together: 12,003 detail rows in three
        // statements of at most 5,000 (5,000 + 5,000 + 2,003), then their three components in one.
        Assert.Equal(OldDetailRows + 3, result.Metrics);
        Assert.Equal(2 + 1, result.Components);
        Assert.Equal(2, result.Reports);
        Assert.Equal(4, result.Batches);
        Assert.Equal(0, await DetailCountAsync(check, seed.Old, ct));
        Assert.Equal(0, await check.AnalysisComponents.CountAsync(c => c.AnalysisReportId == seed.Old, ct));
        // Its totals, the report itself and its evaluation (grade) are untouched.
        Assert.Equal(2, await check.AnalysisMetrics.CountAsync(m => m.AnalysisReportId == seed.Old, ct));
        Assert.True(await check.AnalysisReports.AnyAsync(r => r.Id == seed.Old, ct));
        Assert.Equal(AnalysisGrade.B, (await check.AnalysisEvaluations.SingleAsync(e => e.AnalysisReportId == seed.Old, ct)).Grade);

        // A release that lost its artifacts is no longer retained: its old report is purged too.
        Assert.Equal(0, await DetailCountAsync(check, seed.ExpiredRelease, ct));
        Assert.Equal(1, await check.AnalysisMetrics.CountAsync(m => m.AnalysisReportId == seed.ExpiredRelease, ct));

        // Kept: the retained release's report (by its run, and by its commit once the run was deleted),
        // the newest report of its scanner, a recent report.
        Assert.Equal(3, await DetailCountAsync(check, seed.ReleasedByRun, ct));
        Assert.Equal(1, await check.AnalysisComponents.CountAsync(c => c.AnalysisReportId == seed.ReleasedByRun, ct));
        Assert.Equal(3, await DetailCountAsync(check, seed.ReleasedByCommit, ct));
        Assert.Equal(3, await DetailCountAsync(check, seed.NewestOfScanner, ct));
        Assert.Equal(3, await DetailCountAsync(check, seed.Recent, ct));

        // A second sweep finds nothing left to do.
        await using var again = NewContext();
        var second = await new AnalysisDetailRetentionService(
            new AnalysisDetailRetentionRepository(again),
            NullLogger<AnalysisDetailRetentionService>.Instance).PurgeAsync(Now, ct);
        Assert.Equal((0, 0L, 0L), (second.Reports, second.Metrics, second.Components));
    }

    [Fact]
    public async Task TheNewestOfASameInstantTie_IsTheHigherId_AndEachProjectKeepsTheNewestReportOfItsOwnScanner()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        var (orgA, projectA, pipelineA) = await CreateProjectAsync(ct);
        var (orgB, projectB, pipelineB) = await CreateProjectAsync(ct);
        // Project A: two reports of one scanner at the very same instant: the higher id is the newer one.
        var tieLow = await ReportAsync(orgA, projectA, pipelineA, "arch", "a1", Now.AddDays(-60), 3, components: 0, ct: ct);
        var tieHigh = await ReportAsync(orgA, projectA, pipelineA, "arch", "a2", Now.AddDays(-60), 3, components: 0, ct: ct);
        // Project B: its only "arch" report is the newest of its own scanner although project A has newer ones;
        // its "sbom" reports go by age as usual.
        var onlyArch = await ReportAsync(orgB, projectB, pipelineB, "arch", "b1", Now.AddDays(-70), 3, components: 0, ct: ct);
        var sbomOld = await ReportAsync(orgB, projectB, pipelineB, "sbom", "b2", Now.AddDays(-65), 3, components: 1, ct: ct);
        var sbomNew = await ReportAsync(orgB, projectB, pipelineB, "sbom", "b3", Now.AddDays(-62), 3, components: 1, ct: ct);
        Assert.True(tieHigh.ReportId > tieLow.ReportId);

        AnalysisDetailPurgeResult result;
        await using (var db = NewContext())
        {
            result = await new AnalysisDetailRetentionService(
                new AnalysisDetailRetentionRepository(db),
                NullLogger<AnalysisDetailRetentionService>.Instance).PurgeAsync(Now, ct);
        }

        await using var check = NewContext();
        Assert.Equal(0, await DetailCountAsync(check, tieLow.ReportId, ct));
        Assert.Equal(3, await DetailCountAsync(check, tieHigh.ReportId, ct));
        Assert.Equal(3, await DetailCountAsync(check, onlyArch.ReportId, ct));
        Assert.Equal(0, await DetailCountAsync(check, sbomOld.ReportId, ct));
        Assert.Equal(0, await check.AnalysisComponents.CountAsync(c => c.AnalysisReportId == sbomOld.ReportId, ct));
        Assert.Equal(3, await DetailCountAsync(check, sbomNew.ReportId, ct));
        Assert.Equal(1, await check.AnalysisComponents.CountAsync(c => c.AnalysisReportId == sbomNew.ReportId, ct));
        Assert.Equal((2, 6L, 1L), (result.Reports, result.Metrics, result.Components));
    }

    [Fact]
    public async Task TheSelectionOfExpiredReports_ReadsWhatIsKeptOnce_ThenWalksBoundedPagesWithoutAnyCorrelatedSubquery()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        var (orgId, projectId, pipelineId) = await CreateProjectAsync(ct);
        var old = await ReportAsync(orgId, projectId, pipelineId, "arch", "c1", Now.AddDays(-60), 3, components: 0, ct: ct);
        await ReportAsync(orgId, projectId, pipelineId, "arch", "c2", Now.AddDays(-5), 3, components: 0, ct: ct);

        var commands = new List<string>();
        var options = new DbContextOptionsBuilder<AppDbContext>(BuildOptions())
            .LogTo(commands.Add, new[] { RelationalEventId.CommandExecuting }, Microsoft.Extensions.Logging.LogLevel.Debug, DbContextLoggerOptions.None)
            .Options;
        await using var db = new AppDbContext(options);
        var ids = await new AnalysisDetailRetentionRepository(db).GetReportsWithExpiredDetailAsync(Now.AddDays(-30), [projectId], 20, ct);

        Assert.Equal([old.ReportId], ids);
        // The aliases EF picks (a, a0...) are not asserted: only the shape of each statement.
        var reportCommands = commands.Where(command => command.Contains("FROM \"AnalysisReports\"", StringComparison.Ordinal)).ToList();
        // The newest report of each scanner of the project: grouped once, each group one ordered probe, newest first.
        var newest = Assert.Single(reportCommands, command => command.Contains("GROUP BY", StringComparison.Ordinal));
        Assert.Matches(@"ORDER BY (\w+)\.""CreatedAt"" DESC, \1\.""Id"" DESC\s+LIMIT 1\b", newest);
        // The retained releases: read on their own, never correlated with each report.
        var releases = Assert.Single(commands, command => command.Contains("FROM \"Releases\"", StringComparison.Ordinal));
        Assert.DoesNotContain("\"AnalysisReports\"", releases, StringComparison.Ordinal);
        Assert.DoesNotContain(reportCommands, command => command.Contains("\"Releases\"", StringComparison.Ordinal));
        // One page of candidates: a plain range, ordered and bounded, no subquery at all.
        var page = Assert.Single(reportCommands, command => command.Contains("ORDER BY", StringComparison.Ordinal)
            && !command.Contains("GROUP BY", StringComparison.Ordinal));
        Assert.Matches(@"ORDER BY (\w+)\.""CreatedAt"", \1\.""Id""\s+LIMIT @", page);
        Assert.DoesNotContain("EXISTS", page, StringComparison.Ordinal);
        Assert.Equal(1, Regex.Count(page, "\\bSELECT\\b"));
        // Then the detail probe of that page only.
        var holding = Assert.Single(reportCommands, command => command.Contains("EXISTS", StringComparison.Ordinal));
        Assert.Contains("\"AnalysisMetrics\"", holding, StringComparison.Ordinal);
        Assert.Contains("\"AnalysisComponents\"", holding, StringComparison.Ordinal);
        Assert.Equal(3, reportCommands.Count);
        // Never the former EXISTS over every newer report, which PostgreSQL hash-joined (quadratic) past the 30 s timeout.
        Assert.All(reportCommands, command =>
        {
            Assert.DoesNotMatch(@"\w+\.""CreatedAt"" > \w+\.""CreatedAt""", command);
            Assert.DoesNotMatch(@"\w+\.""Id"" > \w+\.""Id""", command);
        });
    }

    [Fact]
    public async Task ThePagedSelection_WalksPastAPurgedBacklogLargerThanAPage_AndTheStorageBudgetGetsTheOldestPurgeableDate()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        var (orgId, projectId, pipelineId) = await CreateProjectAsync(ct);
        // An already purged backlog (no detail left) wider than two pages, all at the very same instant.
        var backlog = AnalysisDetailRetentionRepository.CandidatePageSize * 2 + 37;
        await BacklogAsync(orgId, projectId, "arch", Now.AddDays(-80), backlog, ct);
        var first = await ReportAsync(orgId, projectId, pipelineId, "arch", "p1", Now.AddDays(-50), 3, components: 0, ct: ct);
        var second = await ReportAsync(orgId, projectId, pipelineId, "arch", "p2", Now.AddDays(-45), 0, components: 2, ct: ct);
        await ReportAsync(orgId, projectId, pipelineId, "arch", "p3", Now.AddDays(-5), 3, components: 0, ct: ct);

        await using (var db = NewContext())
        {
            var repository = new AnalysisDetailRetentionRepository(db);
            // The storage budget path ("Project storage budget sweep failed" in production): bounded statements too.
            Assert.Equal(Now.AddDays(-50), await repository.GetOldestPurgeableReportDateAsync(projectId, Now, ct));
            Assert.Equal([first.ReportId], await repository.GetReportsWithExpiredDetailAsync(Now, [projectId], 1, ct));
            Assert.Equal([first.ReportId, second.ReportId], await repository.GetReportsWithExpiredDetailAsync(Now, [projectId], 20, ct));
            // A report the caller purged only in part is returned again by the same repository.
            Assert.Equal([first.ReportId], await repository.GetReportsWithExpiredDetailAsync(Now, [projectId], 1, ct));
        }

        AnalysisDetailPurgeResult result;
        await using (var db = NewContext())
        {
            result = await new AnalysisDetailRetentionService(
                new AnalysisDetailRetentionRepository(db),
                NullLogger<AnalysisDetailRetentionService>.Instance).PurgeAsync(Now, ct);
        }

        Assert.Equal((2, 3L, 2L), (result.Reports, result.Metrics, result.Components));
        await using var check = NewContext();
        Assert.Null(await new AnalysisDetailRetentionRepository(check).GetOldestPurgeableReportDateAsync(projectId, Now, ct));
    }

    [Fact]
    public async Task TheSelection_KeepsExactlyWhatTheFormerSingleQueryKept_OnEveryKindOfRetainedRelease()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        var (orgA, projectA, pipelineA) = await CreateProjectAsync(ct);
        var (orgB, projectB, pipelineB) = await CreateProjectAsync(ct);
        var reports = new List<int>();
        async Task<(int RunId, int ReportId)> Add(int org, int project, int pipeline, string scanner, string commit, int days, int detail, int components)
        {
            var added = await ReportAsync(org, project, pipeline, scanner, commit, Now.AddDays(-days), detail, components, ct);
            reports.Add(added.ReportId);
            return added;
        }

        var byReleaseRun = await Add(orgA, projectA, pipelineA, "arch", "d1", 90, 3, 0);
        var byArtifactRun = await Add(orgA, projectA, pipelineA, "arch", "d2", 85, 3, 1);
        var byCommit = await Add(orgA, projectA, pipelineA, "sbom", "d3", 80, 0, 2);
        var byArtifact = await Add(orgA, projectA, pipelineA, "arch", "d4", 75, 3, 0);
        var noArtifactRelease = await Add(orgA, projectA, pipelineA, "arch", "d5", 70, 3, 0);
        var otherProjectRelease = await Add(orgA, projectA, pipelineA, "sbom", "d6", 65, 3, 0);
        await Add(orgA, projectA, pipelineA, "arch", "d7", 60, 3, 1);
        await Add(orgA, projectA, pipelineA, "sbom", "d8", 55, 0, 0);
        await Add(orgA, projectA, pipelineA, "arch", "d9", 50, 3, 0);
        await Add(orgA, projectA, pipelineA, "sbom", "da", 45, 3, 0);
        await Add(orgA, projectA, pipelineA, "lint", "db", 40, 3, 0);
        await Add(orgA, projectA, pipelineA, "arch", "dc", 3, 3, 0);
        await Add(orgB, projectB, pipelineB, "arch", "e1", 70, 3, 0);
        await Add(orgB, projectB, pipelineB, "arch", "e2", 60, 3, 0);
        await Add(orgB, projectB, pipelineB, "arch", "e3", 50, 3, 0);

        await using (var db = Context(Now.AddDays(-40)))
        {
            var artifactRun = new PipelineRun { PipelineId = pipelineA, Status = PipelineStatus.Success, StartedAt = Now.AddDays(-84), BranchName = "main", CommitHash = Commit("x1") };
            db.PipelineRuns.Add(artifactRun);
            await db.SaveChangesAsync(ct);
            PipelineArtifact Artifact(int pipelineId, int projectId, int runId, string name) =>
                new() { PipelineId = pipelineId, PipelineRunId = runId, ProjectId = projectId, Name = name, FilePath = name + ".zip", RetentionExpiresAt = Now.AddDays(30) };
            // Recorded by the release (Release.PipelineRunId), its artifact from another run.
            db.Releases.Add(new Release { ProjectId = projectA, Version = "1.0.0", BranchName = "main", Status = ReleaseStatus.Superseded, PipelineRunId = byReleaseRun.RunId, Artifacts = [Artifact(pipelineA, projectA, artifactRun.Id, "r1")] });
            // One of its artifacts comes from the report's run.
            db.Releases.Add(new Release { ProjectId = projectA, Version = "1.1.0", BranchName = "main", Status = ReleaseStatus.Superseded, Artifacts = [Artifact(pipelineA, projectA, byArtifactRun.RunId, "r2")] });
            // Its commit, through an artifact of another run.
            db.Releases.Add(new Release { ProjectId = projectA, Version = "1.2.0", BranchName = "main", Status = ReleaseStatus.Superseded, CommitHash = Commit("d3"), Artifacts = [Artifact(pipelineA, projectA, artifactRun.Id, "r3")] });
            // No artifact left: protects nothing.
            db.Releases.Add(new Release { ProjectId = projectA, Version = "0.9.0", BranchName = "main", Status = ReleaseStatus.Superseded, CreatedByPipelineRunId = noArtifactRelease.RunId, CommitHash = Commit("d5") });
            // A release of another project naming the run of a project A report protects nothing in project A.
            db.Releases.Add(new Release { ProjectId = projectB, Version = "2.0.0", BranchName = "main", Status = ReleaseStatus.Superseded, CreatedByPipelineRunId = otherProjectRelease.RunId, CommitHash = Commit("d6"), Artifacts = [Artifact(pipelineB, projectB, otherProjectRelease.RunId, "r5")] });
            var analysed = Artifact(pipelineA, projectA, artifactRun.Id, "r4");
            db.Releases.Add(new Release { ProjectId = projectA, Version = "1.3.0", BranchName = "main", Status = ReleaseStatus.Superseded, Artifacts = [analysed] });
            await db.SaveChangesAsync(ct);
            // A report that analysed one artifact of a retained release directly, its run and commit unrelated.
            await db.AnalysisReports.Where(report => report.Id == byArtifact.ReportId)
                .ExecuteUpdateAsync(set => set.SetProperty(report => report.PipelineArtifactId, analysed.Id), ct);
            // And reports with no run and no commit at all.
            await db.AnalysisReports.Where(report => report.Id == byCommit.ReportId)
                .ExecuteUpdateAsync(set => set.SetProperty(report => report.PipelineRunId, (int?)null), ct);
            await db.AnalysisReports.Where(report => report.ProjectId == projectB && report.CommitHash == Commit("e1"))
                .ExecuteUpdateAsync(set => set.SetProperty(report => report.PipelineRunId, (int?)null).SetProperty(report => report.CommitHash, (string?)null), ct);
        }

        foreach (var days in new[] { 100, 72, 62, 52, 30, 0 })
        {
            var cutoff = Now.AddDays(-days);
            await using var db = NewContext();
            var expected = await FormerSelection(db, cutoff, [projectA, projectB]).ToListAsync(ct);
            var actual = await new AnalysisDetailRetentionRepository(db).GetReportsWithExpiredDetailAsync(cutoff, [projectB, projectA], 1_000, ct);
            Assert.Equal(expected.Order(), actual.Order());
            // Oldest first within each project, projects in id order.
            var projectOf = await db.AnalysisReports.Where(report => actual.Contains(report.Id))
                .ToDictionaryAsync(report => report.Id, report => (report.ProjectId, report.CreatedAt, report.Id), ct);
            Assert.Equal(actual.Select(id => projectOf[id]).Order(), actual.Select(id => projectOf[id]));
        }

        // The kinds the former query kept are kept here too, and something is purged.
        await using var final = NewContext();
        var purgeable = await new AnalysisDetailRetentionRepository(final).GetReportsWithExpiredDetailAsync(Now, [projectA, projectB], 1_000, ct);
        Assert.DoesNotContain(byReleaseRun.ReportId, purgeable);
        Assert.DoesNotContain(byArtifactRun.ReportId, purgeable);
        Assert.DoesNotContain(byCommit.ReportId, purgeable);
        Assert.DoesNotContain(byArtifact.ReportId, purgeable);
        Assert.Contains(noArtifactRelease.ReportId, purgeable);
        Assert.Contains(otherProjectRelease.ReportId, purgeable);
        Assert.NotEmpty(reports.Except(purgeable));
    }

    /// <summary>The single selection query the detail retention ran until 2026-11-25, kept verbatim as the oracle
    /// of its semantics (it timed out on the production volume, never on these few rows).</summary>
    private static IQueryable<int> FormerSelection(AppDbContext db, DateTime cutoff, IReadOnlyCollection<int> projectIds) =>
        db.AnalysisReports.AsNoTracking()
            .Where(report => report.CreatedAt < cutoff
                && projectIds.Contains(report.ProjectId)
                && (report.Metrics.Any(metric => metric.FilePath != null || metric.Symbol != null)
                    || report.Components.Any())
                && !db.AnalysisReports
                    .Where(newest => newest.ProjectId == report.ProjectId && newest.ScannerKey == report.ScannerKey)
                    .OrderByDescending(newest => newest.CreatedAt)
                    .ThenByDescending(newest => newest.Id)
                    .Take(1)
                    .Any(newest => newest.Id == report.Id)
                && !db.Releases.Any(release => release.ProjectId == report.ProjectId
                    && release.Artifacts.Any()
                    && ((report.PipelineRunId != null
                            && (release.CreatedByPipelineRunId == report.PipelineRunId
                                || release.PipelineRunId == report.PipelineRunId
                                || release.Artifacts.Any(artifact => artifact.PipelineRunId == report.PipelineRunId)))
                        || (report.CommitHash != null && release.CommitHash == report.CommitHash)
                        || (report.PipelineArtifactId != null
                            && release.Artifacts.Any(artifact => artifact.Id == report.PipelineArtifactId)))))
            .Select(report => report.Id);

    /// <summary>Reports whose detail was already purged: only their totals remain, no run, no commit.</summary>
    private async Task BacklogAsync(int orgId, int projectId, string scanner, DateTime at, int count, CancellationToken ct)
    {
        await using var db = Context(at);
        var reports = Enumerable.Range(0, count).Select(_ => new AnalysisReport
        {
            OrganizationId = orgId,
            ProjectId = projectId,
            ScannerKey = scanner,
            ScannerName = scanner,
            ScannerVersion = "1",
            Category = AnalysisCategory.Architecture,
            Status = AnalysisReportStatus.Passed,
            Format = AnalysisReportFormat.MetricsJson,
            ContentHash = Guid.NewGuid().ToString("N"),
            BranchName = "main",
            StartedAt = at,
            CompletedAt = at
        }).ToList();
        db.AnalysisReports.AddRange(reports);
        await db.SaveChangesAsync(ct);
        db.AnalysisMetrics.AddRange(reports.Select(report => new AnalysisMetric { OrganizationId = orgId, ProjectId = projectId, AnalysisReportId = report.Id, Key = "architecture.cycles", Value = 0, Scope = "project", ToolName = "roslyn" }));
        await db.SaveChangesAsync(ct);
    }

    private static Task<int> DetailCountAsync(AppDbContext db, int reportId, CancellationToken ct) =>
        db.AnalysisMetrics.CountAsync(m => m.AnalysisReportId == reportId && (m.FilePath != null || m.Symbol != null), ct);

    private sealed record Seeded(int Old, int ExpiredRelease, int ReleasedByRun, int ReleasedByCommit, int NewestOfScanner, int Recent);

    private async Task<Seeded> SeedAsync(CancellationToken ct)
    {
        var (orgId, projectId, pipelineId) = await CreateProjectAsync(ct);

        var old = await ReportAsync(orgId, projectId, pipelineId, "arch", "c1", Now.AddDays(-60), OldDetailRows, components: 2, grade: AnalysisGrade.B, ct: ct);
        var released = await ReportAsync(orgId, projectId, pipelineId, "arch", "c2", Now.AddDays(-50), 3, components: 1, ct: ct);
        var byCommit = await ReportAsync(orgId, projectId, pipelineId, "arch", "c3", Now.AddDays(-45), 3, components: 0, ct: ct);
        var expired = await ReportAsync(orgId, projectId, pipelineId, "arch", "c4", Now.AddDays(-40), 3, components: 1, ct: ct);
        var newest = await ReportAsync(orgId, projectId, pipelineId, "sbom", "c5", Now.AddDays(-40), 3, components: 0, ct: ct);
        var recent = await ReportAsync(orgId, projectId, pipelineId, "arch", "c6", Now.AddDays(-5), 3, components: 0, ct: ct);

        await using (var db = Context(Now.AddDays(-40)))
        {
            // Retained, by run: the release created by the run of the report, with an artifact of that run.
            var releasedArtifact = new PipelineArtifact { PipelineId = pipelineId, PipelineRunId = released.RunId, ProjectId = projectId, Name = "app", FilePath = "app.zip", RetentionExpiresAt = Now.AddDays(30) };
            db.Releases.Add(new Release { ProjectId = projectId, Version = "1.0.0", BranchName = "main", Status = ReleaseStatus.Deployed, CreatedByPipelineRunId = released.RunId, CommitHash = Commit("c2"), Artifacts = [releasedArtifact] });
            // Retained, by commit: its artifact comes from another run (the report's run is deleted below).
            var otherRun = new PipelineRun { PipelineId = pipelineId, Status = PipelineStatus.Success, StartedAt = Now.AddDays(-45), BranchName = "main", CommitHash = Commit("c3") };
            db.PipelineRuns.Add(otherRun);
            await db.SaveChangesAsync(ct);
            db.Releases.Add(new Release
            {
                ProjectId = projectId,
                Version = "1.1.0",
                BranchName = "main",
                Status = ReleaseStatus.Superseded,
                CommitHash = Commit("c3"),
                Artifacts = [new PipelineArtifact { PipelineId = pipelineId, PipelineRunId = otherRun.Id, ProjectId = projectId, Name = "app", FilePath = "app-11.zip", RetentionExpiresAt = Now.AddDays(30) }]
            });
            // Not retained: a release of the expired report's run whose artifacts were all purged.
            db.Releases.Add(new Release { ProjectId = projectId, Version = "0.9.0", BranchName = "main", Status = ReleaseStatus.Superseded, CreatedByPipelineRunId = expired.RunId, CommitHash = Commit("c4") });
            await db.SaveChangesAsync(ct);
        }
        await using (var db = NewContext())
        {
            // The retention of pipeline runs deleted the run of the "by commit" report: the report stays, unlinked.
            await db.PipelineRuns.Where(run => run.Id == byCommit.RunId).ExecuteDeleteAsync(ct);
        }

        return new Seeded(old.ReportId, expired.ReportId, released.ReportId, byCommit.ReportId, newest.ReportId, recent.ReportId);
    }

    private async Task<(int OrgId, int ProjectId, int PipelineId)> CreateProjectAsync(CancellationToken ct)
    {
        await using var db = Context(Now.AddDays(-90));
        var organization = new Organization { Name = $"Retention {Guid.NewGuid():N}", Slug = $"retention-{Guid.NewGuid():N}" };
        db.Organizations.Add(organization);
        await db.SaveChangesAsync(ct);
        var project = new Project { Name = $"Project {Guid.NewGuid():N}", OrganizationId = organization.Id, DefaultBranch = "main" };
        db.Projects.Add(project);
        await db.SaveChangesAsync(ct);
        var pipeline = new Pipeline { Name = "Quality", ProjectId = project.Id, YamlDefinition = "name: q\ntrigger: manual\nstages: []" };
        db.Pipelines.Add(pipeline);
        await db.SaveChangesAsync(ct);
        return (organization.Id, project.Id, pipeline.Id);
    }

    private async Task<(int RunId, int ReportId)> ReportAsync(
        int orgId, int projectId, int pipelineId, string scanner, string commit, DateTime at, int detailRows,
        int components, CancellationToken ct, AnalysisGrade? grade = null)
    {
        await using var db = Context(at);
        var run = new PipelineRun { PipelineId = pipelineId, Status = PipelineStatus.Success, StartedAt = at, BranchName = "main", CommitHash = Commit(commit) };
        db.PipelineRuns.Add(run);
        await db.SaveChangesAsync(ct);
        var report = new AnalysisReport
        {
            OrganizationId = orgId,
            ProjectId = projectId,
            PipelineRunId = run.Id,
            ScannerKey = scanner,
            ScannerName = scanner,
            ScannerVersion = "1",
            Category = AnalysisCategory.Architecture,
            Status = AnalysisReportStatus.Passed,
            Format = AnalysisReportFormat.MetricsJson,
            ContentHash = Guid.NewGuid().ToString("N"),
            BranchName = "main",
            CommitHash = Commit(commit),
            StartedAt = at,
            CompletedAt = at
        };
        db.AnalysisReports.Add(report);
        await db.SaveChangesAsync(ct);
        db.AnalysisMetrics.AddRange(Enumerable.Range(0, detailRows).Select(index => new AnalysisMetric
        {
            OrganizationId = orgId,
            ProjectId = projectId,
            AnalysisReportId = report.Id,
            Key = "architecture.dependencies",
            Value = 1,
            Scope = "namespace-edge",
            ToolName = "roslyn",
            FilePath = index % 2 == 0 ? $"src/File{index}.cs" : null,
            Symbol = index % 2 == 0 ? null : $"A{index}->B{index}"
        }));
        // The totals of the run: no file, no symbol.
        db.AnalysisMetrics.Add(new AnalysisMetric { OrganizationId = orgId, ProjectId = projectId, AnalysisReportId = report.Id, Key = "architecture.cycles", Value = 0, Scope = "project", ToolName = "roslyn" });
        if (grade is not null)
        {
            db.AnalysisMetrics.Add(new AnalysisMetric { OrganizationId = orgId, ProjectId = projectId, AnalysisReportId = report.Id, Key = "loc.total", Value = 1000, Scope = "project", ToolName = "roslyn" });
            db.AnalysisEvaluations.Add(new AnalysisEvaluation { OrganizationId = orgId, ProjectId = projectId, AnalysisReportId = report.Id, PipelineRunId = run.Id, Status = AnalysisGateStatus.Passed, Grade = grade, EvaluatedAt = at });
        }
        db.AnalysisComponents.AddRange(Enumerable.Range(0, components).Select(index => new AnalysisComponent
        {
            OrganizationId = orgId,
            ProjectId = projectId,
            AnalysisReportId = report.Id,
            Name = $"package{index}",
            Version = "1.0.0"
        }));
        await db.SaveChangesAsync(ct);
        return (run.Id, report.Id);
    }

    private static string Commit(string seed) => seed.PadRight(40, '0');

    /// <summary>A context whose inserts are stamped at <paramref name="at"/>, as they were when written.</summary>
    private AppDbContext Context(DateTime at) => new(BuildOptions(), new FixedTime(at));

    private sealed class FixedTime(DateTime at) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(at);
    }
}
