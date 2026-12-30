// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.Tests.Analysis;

/// <summary>Use the latest candidate root and triggered descendants, merging each domain
/// independently.</summary>
public sealed class AnalysisProjectLatestCandidateGradeTests : IDisposable
{
    private const int ProjectId = 5;

    // These tests select the analysis run tree; the overall letter of a project (the build grade lowered by the open
    // findings) and the deployed grade are tested in AnalysisDeployedQualificationTests.
    private readonly AppDbContext _db;
    private readonly DateTime _now = new(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
    private int _nextId = 1;

    public AnalysisProjectLatestCandidateGradeTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new AppDbContext(options);
        _db.Projects.Add(new Project { Id = ProjectId, Name = "Aetheus", Description = "d", DefaultBranch = "develop" });
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheNewestTree_GivesTheGrade_WhateverItsPipeline_ACandidateTreeIsMergedToItsWorst()
    {
        // R-29: the newest graded run tree gives the grade, a nightly as well as a candidate. The candidate's tree is
        // merged domain by domain (worst D); a newer nightly then replaces it, an older one never does.
        Run(2478, _now.AddHours(-3), sealedCandidate: true);
        Run(2479, _now.AddHours(-3).AddMinutes(1), parentRunId: 2478);
        Evaluate(2478, AnalysisGrade.B, AnalysisGradeDomain.CodeQuality, _now.AddHours(-2));
        Evaluate(2479, AnalysisGrade.D, AnalysisGradeDomain.Security, _now.AddHours(-2).AddMinutes(5));
        await _db.SaveChangesAsync(Ct);

        var candidate = (await new AnalysisProjectSummaryRepository(_db).GetAnalysisGradesAsync([ProjectId], Ct))[ProjectId];

        Assert.Equal(AnalysisGrade.D, candidate.OverallGrade);
        // The run to open is the candidate's root, which shows its children merged.
        Assert.Equal(2478, candidate.PipelineRunId);

        Run(2490, _now.AddHours(-1));
        Evaluate(2490, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddMinutes(-30));
        await _db.SaveChangesAsync(Ct);

        var nightly = (await new AnalysisProjectSummaryRepository(_db).GetAnalysisGradesAsync([ProjectId], Ct))[ProjectId];

        Assert.Equal(AnalysisGrade.A, nightly.OverallGrade);
        Assert.Equal(2490, nightly.PipelineRunId);
    }

    [Fact]
    public async Task WithoutAnyCandidate_TheNewestGradedRunTree_GivesTheGrade()
    {
        Run(300, _now.AddHours(-3));
        Run(301, _now.AddHours(-1));
        Run(302, _now.AddHours(-1).AddMinutes(1), parentRunId: 301);
        Evaluate(300, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddHours(-2));
        Evaluate(301, AnalysisGrade.A, AnalysisGradeDomain.CodeQuality, _now.AddMinutes(-50));
        Evaluate(302, AnalysisGrade.C, AnalysisGradeDomain.Security, _now.AddMinutes(-40));
        await _db.SaveChangesAsync(Ct);

        var grade = (await new AnalysisProjectSummaryRepository(_db).GetAnalysisGradesAsync([ProjectId], Ct))[ProjectId];

        Assert.Equal(AnalysisGrade.C, grade.OverallGrade);
        Assert.Equal(301, grade.PipelineRunId);
    }

    [Fact]
    public async Task ATreeWhoseRootIsStillRunning_IsPartial_AndTheNewestFinishedTreeGivesTheGrade()
    {
        // A nightly root still Running whose Quality child is already graded is a partial tree: it must not become
        // the build grade (nor its PipelineRunId point to a running run); the older finished tree is selected.
        Run(800, _now.AddHours(-5));
        Run(801, _now.AddHours(-5).AddMinutes(1), parentRunId: 800);
        Evaluate(801, AnalysisGrade.C, AnalysisGradeDomain.CodeQuality, _now.AddHours(-4));
        Run(810, _now.AddHours(-1), status: PipelineStatus.Running);
        Run(811, _now.AddHours(-1).AddMinutes(1), parentRunId: 810);
        Evaluate(811, AnalysisGrade.A, AnalysisGradeDomain.CodeQuality, _now.AddMinutes(-30));
        await _db.SaveChangesAsync(Ct);

        var grade = (await new AnalysisProjectSummaryRepository(_db).GetAnalysisGradesAsync([ProjectId], Ct))[ProjectId];

        Assert.Equal(AnalysisGrade.C, grade.OverallGrade);
        Assert.Equal(800, grade.PipelineRunId);
    }

    [Theory]
    [InlineData(PipelineStatus.Running)]
    [InlineData(PipelineStatus.WaitingForApproval)]
    public async Task WithoutAnyFinishedTree_ThereIsNoAnalysisGrade_NotThePartialOne(PipelineStatus rootStatus)
    {
        Run(820, _now.AddHours(-1), status: rootStatus);
        Run(821, _now.AddHours(-1).AddMinutes(1), parentRunId: 820);
        Evaluate(821, AnalysisGrade.A, AnalysisGradeDomain.CodeQuality, _now.AddMinutes(-30));
        await _db.SaveChangesAsync(Ct);

        Assert.Empty(await new AnalysisProjectSummaryRepository(_db).GetAnalysisGradesAsync([ProjectId], Ct));
    }

    [Fact]
    public async Task AProjectNeverGraded_HasNoGrade()
    {
        Run(400, _now);
        await _db.SaveChangesAsync(Ct);

        Assert.Empty(await new AnalysisProjectSummaryRepository(_db).GetAnalysisGradesAsync([ProjectId], Ct));
    }

    [Fact]
    public async Task TheCandidateTree_ShowsTheSecurityDomainOfItsSecurityRun_WhenItsQualityRunTiesOnTheOverallGrade()
    {
        // Keep security grades from the security child even when a tied quality child has an
        // incomplete security domain.
        Run(600, _now.AddHours(-2), sealedCandidate: true);
        Run(601, _now.AddHours(-2).AddMinutes(1), parentRunId: 600);
        Run(602, _now.AddHours(-2).AddMinutes(2), parentRunId: 600);
        EvaluateDomains(601, _now.AddHours(-1),
            Measured(AnalysisGradeDomain.CodeQuality, AnalysisGrade.B), Unmeasured(AnalysisGradeDomain.Security));
        EvaluateDomains(602, _now.AddHours(-1).AddMinutes(1),
            Measured(AnalysisGradeDomain.Security, AnalysisGrade.B), Unmeasured(AnalysisGradeDomain.CodeQuality));
        await _db.SaveChangesAsync(Ct);

        var grade = (await new AnalysisProjectSummaryRepository(_db).GetAnalysisGradesAsync([ProjectId], Ct))[ProjectId];

        var security = grade.Domains.Single(domain => domain.Domain == AnalysisGradeDomain.Security);
        Assert.Equal(AnalysisGrade.B, security.Grade);
        Assert.True(security.Required);
        Assert.Equal(AnalysisGradeCompleteness.Complete, security.Completeness);
        Assert.NotEmpty(security.Measures);
        var codeQuality = grade.Domains.Single(domain => domain.Domain == AnalysisGradeDomain.CodeQuality);
        Assert.Equal(AnalysisGrade.B, codeQuality.Grade);
        Assert.Equal(AnalysisGradeCompleteness.Complete, grade.Completeness);
        Assert.Equal(600, grade.PipelineRunId);
    }

    [Fact]
    public async Task TheNightlyTree_MergesItsRunsDomainByDomain_KeepingTheWorstMeasuredSecurityGrade()
    {
        // A nightly (no candidate seal, so the newest tree) triggers quality, security, security history,
        // QA and extended QA. Security is the worst of the four runs that measured it; quality comes from
        // the quality run, and the extended QA run that could not measure security does not blank it.
        Run(700, _now.AddHours(-4));
        Run(701, _now.AddHours(-4).AddMinutes(1), parentRunId: 700);
        Run(702, _now.AddHours(-4).AddMinutes(2), parentRunId: 700);
        Run(703, _now.AddHours(-4).AddMinutes(3), parentRunId: 700);
        Run(704, _now.AddHours(-4).AddMinutes(4), parentRunId: 700);
        Run(705, _now.AddHours(-4).AddMinutes(5), parentRunId: 700);
        EvaluateDomains(701, _now.AddHours(-3),
            Measured(AnalysisGradeDomain.CodeQuality, AnalysisGrade.A), Unmeasured(AnalysisGradeDomain.Security));
        EvaluateDomains(702, _now.AddHours(-3), Measured(AnalysisGradeDomain.Security, AnalysisGrade.C));
        EvaluateDomains(703, _now.AddHours(-3), Measured(AnalysisGradeDomain.Security, AnalysisGrade.D));
        EvaluateDomains(704, _now.AddHours(-3), Measured(AnalysisGradeDomain.Security, AnalysisGrade.B));
        EvaluateDomains(705, _now.AddHours(-3), Unmeasured(AnalysisGradeDomain.Security, required: true));
        await _db.SaveChangesAsync(Ct);

        var grade = (await new AnalysisProjectSummaryRepository(_db).GetAnalysisGradesAsync([ProjectId], Ct))[ProjectId];

        Assert.Equal(700, grade.PipelineRunId);
        Assert.Equal(AnalysisGrade.D, grade.Domains.Single(domain => domain.Domain == AnalysisGradeDomain.Security).Grade);
        Assert.Equal(AnalysisGrade.A, grade.Domains.Single(domain => domain.Domain == AnalysisGradeDomain.CodeQuality).Grade);
        Assert.Equal(AnalysisGrade.D, grade.OverallGrade);
        Assert.Equal(AnalysisGradeDomain.Security, grade.LimitingDomain);
    }

    [Fact]
    public async Task OpenFindingsSeenOnlyOnAnotherBranch_DoNotLowerTheGradeOfTheGradedBranch()
    {
        // R-66 (option A): ten open medium findings seen only on main stay open, but the grade given by a develop run
        // with no develop finding stays an A (it was a C).
        Run(900, _now.AddHours(-1), branch: "develop");
        Evaluate(900, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddMinutes(-30));
        for (var index = 0; index < 10; index++) Finding(AnalysisSeverity.Medium, "main");
        await _db.SaveChangesAsync(Ct);

        var grade = (await new AnalysisProjectSummaryRepository(_db).GetGradesAsync([ProjectId], Ct))[ProjectId];

        Assert.Equal(AnalysisGrade.A, grade.OverallGrade);
        Assert.Equal(0, grade.Findings!.Counts.Medium);
        Assert.Equal(10, await _db.AnalysisFindings.CountAsync(finding => finding.Status == AnalysisFindingStatus.Open, Ct));
    }

    [Fact]
    public async Task AnOpenHighFindingSeenOnTheGradedBranch_LowersTheGradeToD()
    {
        Run(910, _now.AddHours(-1), branch: "develop");
        Evaluate(910, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddMinutes(-30));
        for (var index = 0; index < 10; index++) Finding(AnalysisSeverity.Medium, "main");
        Finding(AnalysisSeverity.High, "main", "develop");
        await _db.SaveChangesAsync(Ct);

        var grade = (await new AnalysisProjectSummaryRepository(_db).GetGradesAsync([ProjectId], Ct))[ProjectId];

        Assert.Equal(AnalysisGrade.D, grade.OverallGrade);
        Assert.Equal(1, grade.Findings!.Counts.High);
        Assert.Equal(0, grade.Findings.Counts.Medium);
    }

    [Fact]
    public async Task AnOpenCveWatchFindingWithoutBranch_StillCountsInTheGrade()
    {
        // The CVE watch publishes occurrences with no branch and no run: they belong to every branch.
        Run(920, _now.AddHours(-1), branch: "develop");
        Evaluate(920, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddMinutes(-30));
        Finding(AnalysisSeverity.High, [null]);
        await _db.SaveChangesAsync(Ct);

        var grade = (await new AnalysisProjectSummaryRepository(_db).GetGradesAsync([ProjectId], Ct))[ProjectId];

        Assert.Equal(AnalysisGrade.D, grade.OverallGrade);
        Assert.Equal(1, grade.Findings!.Counts.High);
    }

    [Fact]
    public async Task TheSummaryCounts_FollowTheGradedBranch_LikeTheGrade()
    {
        Run(930, _now.AddHours(-1), branch: "develop");
        Evaluate(930, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddMinutes(-30));
        for (var index = 0; index < 10; index++) Finding(AnalysisSeverity.Medium, "main");
        Finding(AnalysisSeverity.High, [null]);
        await _db.SaveChangesAsync(Ct);

        var summary = await new AnalysisProjectSummaryRepository(_db).GetAsync(ProjectId, Ct);

        Assert.Equal(1, summary.OpenCount);
        Assert.Equal(1, summary.HighCount);
        Assert.Equal(0, summary.MediumCount);
        Assert.Equal(AnalysisGrade.D, summary.Grade!.OverallGrade);
    }

    [Fact]
    public async Task ThePortfolio_GradesAndCountsOnlyTheGradedBranch_AFindingSeenOnlyOnAnOldMainAnalysisNoLongerWeighs()
    {
        // The LE case: two open findings seen once by an analysis of main, every later analysis on develop. They stay
        // open and listed, but neither the portfolio grade nor its counts take them; the develop finding still does.
        GivenAnOrganization();
        Run(940, _now.AddHours(-1), branch: "develop");
        Evaluate(940, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddMinutes(-30));
        Finding(AnalysisSeverity.Critical, "main");
        Finding(AnalysisSeverity.High, "main");
        Finding(AnalysisSeverity.Medium, "develop");
        await _db.SaveChangesAsync(Ct);

        var project = Assert.Single(await new AnalysisPortfolioProjectRepository(_db).GetAsync(null, Ct));

        Assert.Equal(AnalysisGrade.B, project.Grade!.OverallGrade);
        Assert.Equal(1, project.OpenCount);
        Assert.Equal(0, project.CriticalCount);
        Assert.Equal(0, project.HighCount);
        Assert.Equal(3, await _db.AnalysisFindings.CountAsync(finding => finding.Status == AnalysisFindingStatus.Open, Ct));
    }

    [Fact]
    public async Task ThePortfolio_StillCountsAHighFindingSeenOnTheGradedBranch()
    {
        GivenAnOrganization();
        Run(950, _now.AddHours(-1), branch: "develop");
        Evaluate(950, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddMinutes(-30));
        Finding(AnalysisSeverity.High, "main", "develop");
        await _db.SaveChangesAsync(Ct);

        var project = Assert.Single(await new AnalysisPortfolioProjectRepository(_db).GetAsync(null, Ct));

        Assert.Equal(AnalysisGrade.D, project.Grade!.OverallGrade);
        Assert.Equal(1, project.OpenCount);
        Assert.Equal(1, project.HighCount);
    }

    [Fact]
    public async Task ThePortfolio_OfAProjectWithoutGrade_CountsAllItsOpenFindings()
    {
        GivenAnOrganization();
        Finding(AnalysisSeverity.High, "main");
        Finding(AnalysisSeverity.Critical, "develop");
        await _db.SaveChangesAsync(Ct);

        var project = Assert.Single(await new AnalysisPortfolioProjectRepository(_db).GetAsync(null, Ct));

        Assert.Null(project.Grade);
        Assert.Equal(2, project.OpenCount);
        Assert.Equal(1, project.HighCount);
        Assert.Equal(1, project.CriticalCount);
    }

    /// <summary>The portfolio reads the project's organization name.</summary>
    private void GivenAnOrganization()
    {
        var organization = new Organization { Id = 1, Name = "LyraEuropa", Slug = "lyraeuropa" };
        _db.Organizations.Add(organization);
        _db.Projects.Local.Single(project => project.Id == ProjectId).Organization = organization;
    }

    /// <summary>One open finding of the project with one occurrence per given branch (null: no branch, the CVE
    /// watch's).</summary>
    private void Finding(AnalysisSeverity severity, params string?[] branches)
    {
        var id = _nextId++;
        var finding = new AnalysisFinding
        {
            Id = id,
            ProjectId = ProjectId,
            Fingerprint = id.ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(64, '0'),
            RuleId = "rule",
            Severity = severity,
            Title = "finding",
            Message = "finding",
            Status = AnalysisFindingStatus.Open,
            FirstSeenAt = _now,
            LastSeenAt = _now,
            CreatedAt = _now,
            UpdatedAt = _now
        };
        foreach (var branch in branches)
        {
            var reportId = _nextId++;
            _db.AnalysisReports.Add(new AnalysisReport
            {
                Id = reportId,
                ProjectId = ProjectId,
                BranchName = branch,
                ScannerKey = "scanner",
                Status = AnalysisReportStatus.Passed,
                CompletedAt = _now
            });
            finding.Occurrences.Add(new AnalysisFindingOccurrence
            {
                Id = _nextId++,
                AnalysisReportId = reportId,
                BranchName = branch,
                ScannerKey = "scanner",
                CreatedAt = _now
            });
        }
        _db.AnalysisFindings.Add(finding);
    }

    private void Run(
        int runId, DateTime startedAt, bool sealedCandidate = false, int? parentRunId = null,
        PipelineStatus status = PipelineStatus.Success, string? branch = null)
    {
        _db.PipelineRuns.Add(new PipelineRun { Id = runId, PipelineId = 1, Status = status, StartedAt = startedAt, BranchName = branch });
        if (sealedCandidate)
            _db.PipelineStepRuns.Add(new PipelineStepRun
            {
                Id = _nextId++,
                PipelineRunId = runId,
                StageName = "Seal",
                StepName = "assurance",
                Status = TaskExecutionStatus.Success,
                OutputVariablesJson = "{\"CANDIDATE_DEPLOYABLE\":\"false\",\"CANDIDATE_ASSURANCE_GRADE\":\"D\"}"
            });
        if (parentRunId is { } parent)
            _db.PipelineStepRuns.Add(new PipelineStepRun
            {
                Id = _nextId++,
                PipelineRunId = parent,
                StageName = "CI",
                StepName = "trigger",
                Status = TaskExecutionStatus.Success,
                TriggeredRunId = runId
            });
    }

    private void Evaluate(int runId, AnalysisGrade grade, AnalysisGradeDomain domain, DateTime evaluatedAt) =>
        EvaluateDomains(runId, evaluatedAt, Measured(domain, grade));

    /// <summary>One evaluation of the run, its snapshot holding the given domains as the engine writes them.</summary>
    private void EvaluateDomains(int runId, DateTime evaluatedAt, params AnalysisGradeDomainDto[] domains)
    {
        var required = domains.Where(domain => domain.Required).ToList();
        var complete = required.Count > 0 && required.All(domain => domain.Grade.HasValue);
        var grade = complete ? required.Max(domain => domain.Grade) : null;
        var snapshot = new AnalysisGradeSummaryDto
        {
            EvaluatedAt = evaluatedAt,
            OverallGrade = grade,
            Completeness = complete ? AnalysisGradeCompleteness.Complete : AnalysisGradeCompleteness.Incomplete,
            Domains = [.. domains.Select(domain => domain with { EvaluatedAt = evaluatedAt })]
        };
        var id = _nextId++;
        _db.AnalysisEvaluations.Add(new AnalysisEvaluation
        {
            Id = id,
            ProjectId = ProjectId,
            AnalysisReportId = id,
            PipelineRunId = runId,
            Status = AnalysisGateStatus.Passed,
            Grade = grade,
            GradeCompleteness = snapshot.Completeness,
            GradeSnapshotJson = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            EvaluatedAt = evaluatedAt,
            CreatedAt = evaluatedAt
        });
    }

    private static AnalysisGradeDomainDto Measured(AnalysisGradeDomain domain, AnalysisGrade grade)
    {
        var observed = grade switch
        {
            AnalysisGrade.A => 100,
            AnalysisGrade.B => 85,
            AnalysisGrade.C => 75,
            AnalysisGrade.D => 65,
            AnalysisGrade.E => 55,
            _ => 45
        };
        return new AnalysisGradeDomainDto
        {
            Domain = domain,
            Grade = grade,
            Required = true,
            Completeness = AnalysisGradeCompleteness.Complete,
            Measures =
            [
                new AnalysisGradeMeasureDto
                {
                    Key = domain.ToString(),
                    Domain = domain,
                    Grade = grade,
                    Required = true,
                    Observed = true,
                    ObservedValue = observed,
                    Direction = AnalysisMetricDirection.HigherIsBetter,
                    AThreshold = 90,
                    BThreshold = 80,
                    CThreshold = 70,
                    DThreshold = 60,
                    EThreshold = 50
                }
            ]
        };
    }

    // A domain the run's grading does not measure: advisory (or required but without evidence), no grade.
    private static AnalysisGradeDomainDto Unmeasured(AnalysisGradeDomain domain, bool required = false) => new()
    {
        Domain = domain,
        Required = required,
        Completeness = AnalysisGradeCompleteness.Incomplete
    };
}
