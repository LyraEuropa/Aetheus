// SPDX-License-Identifier: EUPL-1.2
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// The analysis portfolio's project tiles (<c>GET /api/analysis/portfolio/projects</c>) read on a multi-project volume:
/// eleven projects, each with forty graded develop runs, their main reports and the CVE watch's branchless report.
/// The counts are asserted against the rules they implement (R-7 severities, R-66 graded branch plus branchless
/// findings, all open findings for an ungraded project), the commands are counted and each command's duration is
/// written to the test output; the guard bounds the command count, never a wall-clock time.
/// </summary>
public sealed class AnalysisPortfolioProjectsVolumeIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private const int ProjectCount = 11;
    private const int RunsPerProject = 40;
    private const int FindingsPerProject = 150;
    // The project tiles, the graded run evaluations, their snapshots, the run tree walk (at most a few levels), the
    // roots, the deployed release and findings counts: a fixed number, whatever the number of projects.
    private const int CommandBudget = 8;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task GetAsync_CountsEachProjectLikeItsRules_InABoundedNumberOfCommands()
    {
        await fixture.ResetAsync();
        var seeded = await SeedAsync();

        var recorder = new DurationRecorder();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(fixture.ConnectionString)
            .AddInterceptors(recorder)
            .Options;
        await using var db = new AppDbContext(options);
        var repository = new AnalysisPortfolioProjectRepository(db);
        // Warm-up: the model and the plans are built once in a long-running backend.
        await repository.GetAsync(null, Ct);
        await repository.GetAsync(null, Ct);

        var timings = new List<double>();
        List<AnalysisPortfolioProjectDto> projects = [];
        for (var attempt = 0; attempt < 5; attempt++)
        {
            recorder.Clear();
            var stopwatch = Stopwatch.StartNew();
            projects = await repository.GetAsync(null, Ct);
            stopwatch.Stop();
            timings.Add(stopwatch.Elapsed.TotalMilliseconds);
        }
        timings.Sort();
        var output = new StringBuilder();
        output.AppendLine(CultureInfo.InvariantCulture,
            $"=== portfolio projects: {recorder.Commands.Count} command(s), median {timings[timings.Count / 2]:F1} ms, min {timings[0]:F1} ms, max {timings[^1]:F1} ms");
        foreach (var (text, duration) in recorder.Commands)
            output.AppendLine(CultureInfo.InvariantCulture, $"{duration.TotalMilliseconds,8:F1} ms  {text}");
        output.AppendLine(JsonSerializer.Serialize(projects));
        TestContext.Current.TestOutputHelper?.WriteLine(output.ToString());

        Assert.Equal(ProjectCount, projects.Count);
        foreach (var project in projects)
        {
            var expected = seeded[project.ProjectId];
            Assert.Equal(expected.Graded, project.Grade is not null);
            Assert.Equal(expected.ReportCount, project.ReportCount);
            Assert.Equal(expected.NewCount, project.NewCount);
            Assert.Equal(expected.Open, project.OpenCount);
            Assert.Equal(expected.Critical, project.CriticalCount);
            Assert.Equal(expected.High, project.HighCount);
            if (project.Grade is { } grade)
            {
                var counts = grade.Findings!.Counts;
                Assert.Equal(expected.Critical, counts.Critical);
                Assert.Equal(expected.High, counts.High);
                Assert.Equal(expected.Medium, counts.Medium);
                Assert.Equal(expected.Low, counts.Low);
                Assert.Equal(expected.Info, counts.Info);
            }
        }
        Assert.True(recorder.Commands.Count <= CommandBudget,
            $"The portfolio projects sent {recorder.Commands.Count} SQL commands (budget {CommandBudget}).");
    }

    private sealed record Expected(
        bool Graded, int ReportCount, int NewCount, int Open, int Critical, int High, int Medium, int Low, int Info);

    private static readonly AnalysisSeverity[] Severities =
        [AnalysisSeverity.Critical, AnalysisSeverity.High, AnalysisSeverity.Medium, AnalysisSeverity.Low, AnalysisSeverity.Info, AnalysisSeverity.None];

    // Finding i of a project: severity cycles over the six values; every seventh is fixed; i % 3 says where it is seen:
    // 0 = main only (does not count beside a develop grade), 1 = develop, 2 = the CVE watch, without branch.
    private async Task<Dictionary<int, Expected>> SeedAsync()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(fixture.ConnectionString).Options;
        await using var seed = new AppDbContext(options);
        await seed.Database.MigrateAsync(Ct);
        seed.ChangeTracker.AutoDetectChangesEnabled = false;
        var organizationId = await seed.Organizations.OrderBy(item => item.Id).Select(item => item.Id).FirstAsync(Ct);
        var snapshotJson = JsonSerializer.Serialize(Snapshot(DateTime.UtcNow), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var expected = new Dictionary<int, Expected>();
        var serial = 0;

        for (var p = 0; p < ProjectCount; p++)
        {
            // The last project has no graded run: it counts all its open findings.
            var graded = p < ProjectCount - 1;
            var now = DateTime.UtcNow.AddHours(-p);
            var project = new Project
            {
                Name = string.Create(CultureInfo.InvariantCulture, $"Portfolio {p:D2}"),
                OrganizationId = organizationId,
                DefaultBranch = "main"
            };
            seed.Projects.Add(project);
            var pipeline = new Pipeline { Name = "ci", Project = project };
            seed.Pipelines.Add(pipeline);

            AnalysisReport NewReport(string? branch, PipelineRun? run, int index) => new()
            {
                OrganizationId = organizationId,
                Project = project,
                PipelineRun = run,
                BranchName = branch,
                ScannerKey = "opengrep",
                ScannerName = "OpenGrep",
                ScannerVersion = "1.0",
                Category = AnalysisCategory.Sast,
                Status = AnalysisReportStatus.Passed,
                Format = AnalysisReportFormat.Sarif,
                ContentHash = (++serial).ToString(CultureInfo.InvariantCulture).PadLeft(64, 'e'),
                StartedAt = now.AddMinutes(index - RunsPerProject - 1),
                CompletedAt = now.AddMinutes(index - RunsPerProject),
                CreatedAt = now.AddMinutes(index - RunsPerProject)
            };

            var findings = Enumerable.Range(0, FindingsPerProject).Select(i => new AnalysisFinding
            {
                OrganizationId = organizationId,
                Project = project,
                Fingerprint = (++serial).ToString(CultureInfo.InvariantCulture).PadLeft(64, 'f'),
                RuleId = "rule",
                Category = AnalysisCategory.Sast,
                Severity = Severities[i % Severities.Length],
                Confidence = AnalysisConfidence.High,
                Title = "finding",
                Message = "finding",
                Status = i % 7 == 0 ? AnalysisFindingStatus.Fixed : AnalysisFindingStatus.Open,
                FirstSeenAt = now,
                LastSeenAt = now,
                CreatedAt = now,
                UpdatedAt = now
            }).ToList();
            seed.AnalysisFindings.AddRange(findings);

            var reports = new List<AnalysisReport>();
            void Occur(AnalysisReport report, int where, bool isNew)
            {
                for (var i = where; i < FindingsPerProject; i += 3)
                    report.Occurrences.Add(new AnalysisFindingOccurrence
                    {
                        AnalysisFinding = findings[i],
                        LocationHash = findings[i].Fingerprint,
                        ToolName = "OpenGrep",
                        ScannerKey = "opengrep",
                        BranchName = report.BranchName,
                        RuleId = "rule",
                        Message = "finding",
                        IsNew = isNew,
                        CreatedAt = report.CreatedAt
                    });
            }

            for (var r = 0; r < RunsPerProject; r++)
            {
                var run = new PipelineRun
                {
                    Pipeline = pipeline,
                    Status = PipelineStatus.Success,
                    BranchName = "develop",
                    StartedAt = now.AddMinutes(r - RunsPerProject - 1),
                    CompletedAt = now.AddMinutes(r - RunsPerProject)
                };
                seed.PipelineRuns.Add(run);
                var develop = NewReport("develop", run, r);
                Occur(develop, 1, r == 0);
                var main = NewReport("main", null, r);
                Occur(main, 0, r == 0);
                reports.Add(develop);
                reports.Add(main);
                if (graded)
                    seed.AnalysisEvaluations.Add(new AnalysisEvaluation
                    {
                        OrganizationId = organizationId,
                        Project = project,
                        AnalysisReport = develop,
                        PipelineRun = run,
                        Status = AnalysisGateStatus.Passed,
                        Grade = AnalysisGrade.A,
                        GradeCompleteness = AnalysisGradeCompleteness.Complete,
                        GradeSnapshotJson = snapshotJson,
                        EvaluatedAt = develop.CompletedAt,
                        CreatedAt = develop.CompletedAt
                    });
            }
            var watch = NewReport(null, null, RunsPerProject);
            Occur(watch, 2, true);
            reports.Add(watch);
            seed.AnalysisReports.AddRange(reports);
            seed.ChangeTracker.DetectChanges();
            await seed.SaveChangesAsync(Ct);
            seed.ChangeTracker.Clear();

            var counted = Enumerable.Range(0, FindingsPerProject)
                .Where(i => i % 7 != 0 && (!graded || i % 3 != 0))
                .Select(i => Severities[i % Severities.Length])
                .ToList();
            int Count(params AnalysisSeverity[] severities) => counted.Count(severities.Contains);
            expected[project.Id] = new Expected(
                graded,
                reports.Count,
                FindingsPerProject,
                counted.Count,
                Count(AnalysisSeverity.Critical),
                Count(AnalysisSeverity.High),
                Count(AnalysisSeverity.Medium),
                Count(AnalysisSeverity.Low),
                Count(AnalysisSeverity.Info, AnalysisSeverity.None));
        }
        return expected;
    }

    private static AnalysisGradeSummaryDto Snapshot(DateTime now) => new()
    {
        EvaluatedAt = now,
        OverallGrade = AnalysisGrade.A,
        Completeness = AnalysisGradeCompleteness.Complete,
        Domains =
        [
            new AnalysisGradeDomainDto
            {
                Domain = AnalysisGradeDomain.Security,
                Grade = AnalysisGrade.A,
                Required = true,
                Completeness = AnalysisGradeCompleteness.Complete,
                EvaluatedAt = now,
                Measures =
                [
                    new AnalysisGradeMeasureDto
                    {
                        Key = "security",
                        Domain = AnalysisGradeDomain.Security,
                        Grade = AnalysisGrade.A,
                        Required = true,
                        Observed = true,
                        ObservedValue = 100,
                        Direction = AnalysisMetricDirection.HigherIsBetter,
                        AThreshold = 90,
                        BThreshold = 80,
                        CThreshold = 70,
                        DThreshold = 60,
                        EThreshold = 50
                    }
                ]
            }
        ]
    };

    private sealed class DurationRecorder : DbCommandInterceptor
    {
        private readonly List<(string Text, TimeSpan Duration)> _commands = [];

        public IReadOnlyList<(string Text, TimeSpan Duration)> Commands => _commands;

        public void Clear() => _commands.Clear();

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            var text = command.CommandText.ReplaceLineEndings(" ");
            _commands.Add((text.Length <= 160 ? text : text[..160], eventData.Duration));
            return ValueTask.FromResult(result);
        }
    }
}
