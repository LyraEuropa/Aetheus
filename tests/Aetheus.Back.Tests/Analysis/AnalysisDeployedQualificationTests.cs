// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.Tests.Analysis;

/// <summary>R-29: a project has two grades. The build grade (<c>OverallGrade</c>) is the grade of its latest finished
/// graded run lowered by its open findings; the deployed grade (<c>Qualification</c>) is the sealed verdict of the
/// release deployed in production (R-12, R-20). R-24: a grade below A always carries its reasons.</summary>
public sealed class AnalysisDeployedQualificationTests : IDisposable
{
    private const int ProjectId = 5;
    private const string FlakyTest = "Aetheus.Back.IntegrationTests.HubRefusalLoggingIntegrationTests.OtherHubException_StaysAnErrorLine";
    private readonly AppDbContext _db;
    private readonly DateTime _now = new(2026, 11, 5, 12, 0, 0, DateTimeKind.Utc);
    private int _nextId = 1;

    public AnalysisDeployedQualificationTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new AppDbContext(options);
        _db.Projects.Add(new Project { Id = ProjectId, Name = "Aetheus", Description = "d", DefaultBranch = "develop" });
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<AnalysisGradeSummaryDto?> GradeAsync()
    {
        await _db.SaveChangesAsync(Ct);
        return (await new AnalysisProjectSummaryRepository(_db).GetGradesAsync([ProjectId], Ct)).GetValueOrDefault(ProjectId);
    }

    [Fact]
    public async Task ADeployedRelease_SealedNotDeployable_IsDeployedF_WhileTheBuildGradeStaysTheRunsA()
    {
        // The R-20 case: the analysis of the run is A everywhere, but the seal refused the release because required
        // tests failed. The deployed grade is F with its reason; the build grade is the run's own A.
        Run(3092, _now.AddHours(-3), buildNumber: 339);
        Evaluate(3092, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddHours(-2));
        Evaluate(3092, AnalysisGrade.A, AnalysisGradeDomain.CodeQuality, _now.AddHours(-2));
        Release("1.5.30", ReleaseStatus.Deployed, runId: 3092, AnalysisGrade.A, deployable: false, blocking: 2, commit: "76660953aaaa");

        var grade = await GradeAsync();

        Assert.NotNull(grade);
        Assert.Equal(AnalysisGrade.A, grade.OverallGrade);
        Assert.Empty(grade.Reasons!);
        var qualification = grade.Qualification;
        Assert.NotNull(qualification);
        Assert.Equal(AnalysisQualificationState.DeployedNotDeployable, qualification.State);
        Assert.Equal(AnalysisGrade.F, qualification.Grade);
        Assert.Equal("1.5.30", qualification.ReleaseVersion);
        Assert.Equal(3092, qualification.PipelineRunId);
        Assert.Equal(339, qualification.PipelineRunNumber);
        Assert.Equal(2, qualification.BlockingTestCount);
        var reason = Assert.Single(qualification.Reasons);
        Assert.Equal(AnalysisGradeReasonKind.NotDeployable, reason.Kind);
        Assert.Equal(2, reason.Count);
        Assert.Equal(AnalysisGrade.A, DomainGrade(grade, AnalysisGradeDomain.Security));
        Assert.DoesNotContain(grade.Domains, domain => domain.Grade == AnalysisGrade.F);
    }

    [Fact]
    public async Task R24_TheProdCase_ASealOfBLoweredByOneFlakyTest_NamesTheTest_WhileTheBuildGradeIsA()
    {
        // Project Aetheus in production: every domain and the findings line are A, the deployed release is sealed B
        // because the candidate had one flaky test. The deployed grade says so, with the test's name and the run.
        Run(3377, _now.AddHours(-3), buildNumber: 356);
        Evaluate(3377, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddHours(-2));
        Release("1.6.17", ReleaseStatus.Deployed, runId: 3377, AnalysisGrade.B, deployable: true, blocking: 0, reasons:
        [
            new AnalysisGradeReasonDto
            {
                Kind = AnalysisGradeReasonKind.FlakyTests, Subject = "currentIntegration", Detail = FlakyTest, Count = 1
            }
        ]);

        var grade = await GradeAsync();

        Assert.NotNull(grade);
        Assert.Equal(AnalysisGrade.A, grade.OverallGrade);
        var qualification = grade.Qualification!;
        Assert.Equal(AnalysisQualificationState.DeployedSealed, qualification.State);
        Assert.Equal(AnalysisGrade.B, qualification.Grade);
        Assert.Equal(3377, qualification.PipelineRunId);
        Assert.Equal(356, qualification.PipelineRunNumber);
        var reason = Assert.Single(qualification.Reasons);
        Assert.Equal(AnalysisGradeReasonKind.FlakyTests, reason.Kind);
        Assert.Equal("currentIntegration", reason.Subject);
        Assert.Equal(FlakyTest, reason.Detail);
        Assert.Equal(1, reason.Count);
    }

    [Fact]
    public async Task R24_ASealBelowA_WhoseReleaseRecordedNoDetail_SaysSo_InsteadOfShowingABareLetter()
    {
        Run(3100, _now.AddHours(-3), buildNumber: 340);
        Evaluate(3100, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddHours(-2));
        Release("1.5.31", ReleaseStatus.Deployed, runId: 3100, AnalysisGrade.B, deployable: true, blocking: 0);

        var grade = await GradeAsync();

        var reason = Assert.Single(grade!.Qualification!.Reasons);
        Assert.Equal(AnalysisGradeReasonKind.SealWithoutDetail, reason.Kind);
        Assert.Equal(AnalysisGrade.B, reason.Grade);
    }

    [Fact]
    public async Task R29_TheWordmorrowCase_ADeployedCWithAnFNightly_IsBuildFAndDeployedC()
    {
        // Wordmorrow in production: the deployed release is sealed C (candidate run 3238), the latest nightly (run
        // 3391, finished, its extended QA child graded F) is F. The project grade is the nightly's F, the deployed
        // grade stays C; the build grade opens the nightly's run.
        Run(3238, _now.AddDays(-3), buildNumber: 6);
        Evaluate(3238, AnalysisGrade.A, AnalysisGradeDomain.CodeQuality, _now.AddDays(-3).AddHours(1));
        Release("c-43c78eed", ReleaseStatus.Deployed, runId: 3238, AnalysisGrade.C, deployable: true, blocking: 0);
        Run(3391, _now.AddHours(-5), buildNumber: 7);
        Run(3392, _now.AddHours(-5).AddMinutes(1), buildNumber: 13, parentRunId: 3391);
        Evaluate(3392, AnalysisGrade.F, AnalysisGradeDomain.Security, _now.AddHours(-4));

        var grade = await GradeAsync();

        Assert.NotNull(grade);
        Assert.Equal(AnalysisGrade.F, grade.OverallGrade);
        Assert.Equal(3391, grade.PipelineRunId);
        Assert.Equal(AnalysisGradeDomain.Security, grade.LimitingDomain);
        var reason = Assert.Single(grade.Reasons!);
        Assert.Equal(AnalysisGradeReasonKind.LimitingDomain, reason.Kind);
        Assert.Equal(nameof(AnalysisGradeDomain.Security), reason.Subject);
        Assert.Equal(AnalysisGrade.C, grade.Qualification!.Grade);
        Assert.Equal(3238, grade.Qualification.PipelineRunId);
    }

    [Fact]
    public async Task R29_TheBuildGradeIsTheLatestFinishedRun_AnOlderWorseRunDoesNotCount()
    {
        Run(3000, _now.AddHours(-10), buildNumber: 300);
        Evaluate(3000, AnalysisGrade.F, AnalysisGradeDomain.Security, _now.AddHours(-9));
        Run(3100, _now.AddHours(-3), buildNumber: 340);
        Evaluate(3100, AnalysisGrade.B, AnalysisGradeDomain.Security, _now.AddHours(-2));

        var grade = await GradeAsync();

        Assert.Equal(AnalysisGrade.B, grade!.OverallGrade);
        Assert.Equal(3100, grade.PipelineRunId);
    }

    [Fact]
    public async Task R29_ARunStillRunning_IsNotFinished_SoItsGradeIsNotTheBuildGradeYet()
    {
        Run(3000, _now.AddHours(-10), buildNumber: 300);
        Evaluate(3000, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddHours(-9));
        Run(3100, _now.AddHours(-1), buildNumber: 340, status: PipelineStatus.Running);
        Evaluate(3100, AnalysisGrade.F, AnalysisGradeDomain.Security, _now.AddMinutes(-30));

        var grade = await GradeAsync();

        Assert.Equal(AnalysisGrade.A, grade!.OverallGrade);
        Assert.Equal(3000, grade.PipelineRunId);
    }

    [Theory]
    [InlineData(AnalysisSeverity.Critical, AnalysisGrade.F)]
    [InlineData(AnalysisSeverity.High, AnalysisGrade.D)]
    [InlineData(AnalysisSeverity.Medium, AnalysisGrade.B)]
    public async Task AnOpenFinding_LowersTheBuildGrade_AndSaysSo_WithoutTouchingTheDeployedGrade(AnalysisSeverity severity, AnalysisGrade expected)
    {
        Run(3100, _now.AddHours(-3), buildNumber: 340);
        Evaluate(3100, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddHours(-2));
        Release("1.5.31", ReleaseStatus.Deployed, runId: 3100, AnalysisGrade.A, deployable: true, blocking: 0);
        Finding(1, severity, AnalysisFindingStatus.Open);

        var grade = await GradeAsync();

        Assert.Equal(expected, grade!.OverallGrade);
        Assert.Equal(expected, grade.Findings!.Grade);
        Assert.Equal(1, AnalysisFindingScore.Total(grade.Findings.Counts));
        Assert.Null(grade.LimitingDomain);
        var reason = Assert.Single(grade.Reasons!);
        Assert.Equal(AnalysisGradeReasonKind.OpenFindings, reason.Kind);
        Assert.Equal(1, reason.Count);
        Assert.Equal(AnalysisGrade.A, grade.Qualification!.Grade);
        Assert.Empty(grade.Qualification.Reasons);
    }

    /// <summary>The production case of 2026-11-22 (run 3560, a package pipeline of the Aetheus project): Security A and
    /// CodeQuality A required, Reliability, Architecture and Performance ungraded and not required. The run itself is
    /// an A limited by Security; one open high finding of the project (a scan or the vulnerability watch, outside the
    /// run's own reports) lowers the build grade to D. The grade then names the findings as its reason, and no domain
    /// limits it, since no domain is below A.</summary>
    [Theory]
    [InlineData(0, AnalysisGrade.A)]
    [InlineData(1, AnalysisGrade.D)]
    public async Task TheRun3560DomainSet_AllGradedDomainsA_IsLoweredToDOnlyByAnOpenHighFinding_AndSaysSo(
        int openHighFindings, AnalysisGrade expected)
    {
        Run(3560, _now.AddHours(-3), buildNumber: 900);
        _db.AnalysisEvaluations.Add(Run3560Evaluation(_nextId++, _now.AddHours(-2)));
        for (var index = 0; index < openHighFindings; index++)
            Finding(100 + index, AnalysisSeverity.High, AnalysisFindingStatus.Open);

        var grade = await GradeAsync();

        Assert.NotNull(grade);
        Assert.Equal(3560, grade.PipelineRunId);
        Assert.Equal(AnalysisGrade.F, grade.MinimumGrade);
        Assert.Equal(AnalysisGradeCompleteness.Complete, grade.Completeness);
        Assert.Equal(AnalysisGrade.A, DomainGrade(grade, AnalysisGradeDomain.Security));
        Assert.Equal(AnalysisGrade.A, DomainGrade(grade, AnalysisGradeDomain.CodeQuality));
        Assert.Null(DomainGrade(grade, AnalysisGradeDomain.Reliability));
        Assert.Null(DomainGrade(grade, AnalysisGradeDomain.Architecture));
        Assert.Null(DomainGrade(grade, AnalysisGradeDomain.Performance));
        Assert.Equal(expected, grade.OverallGrade);
        Assert.Equal(expected, grade.Findings!.Grade);
        if (openHighFindings == 0)
        {
            Assert.Equal(AnalysisGradeDomain.Security, grade.LimitingDomain);
            Assert.Empty(grade.Reasons!);
            return;
        }
        Assert.Null(grade.LimitingDomain);
        var reason = Assert.Single(grade.Reasons!);
        Assert.Equal(AnalysisGradeReasonKind.OpenFindings, reason.Kind);
        Assert.Equal(AnalysisGrade.D, reason.Grade);
        Assert.Equal(openHighFindings, reason.Count);
    }

    // The snapshot run 3560 stored: every domain listed, as AnalysisGradeEngine writes it, only Security and CodeQuality
    // required and graded.
    private static AnalysisEvaluation Run3560Evaluation(int id, DateTime evaluatedAt)
    {
        AnalysisGradeDomainDto Domain(AnalysisGradeDomain domain, AnalysisGrade? grade) => new()
        {
            Domain = domain,
            Grade = grade,
            Required = grade.HasValue,
            Completeness = grade.HasValue ? AnalysisGradeCompleteness.Complete : AnalysisGradeCompleteness.Incomplete,
            CommitHash = "9fd8b73e8",
            EvaluatedAt = evaluatedAt,
            Measures = grade.HasValue
                ?
                [
                    new AnalysisGradeMeasureDto
                    {
                        Key = $"grade.{domain}", Domain = domain, Grade = grade, Required = true, Observed = true,
                        ObservedValue = 0, Direction = AnalysisMetricDirection.LowerIsBetter, AThreshold = 0
                    }
                ]
                : []
        };
        var snapshot = new AnalysisGradeSummaryDto
        {
            EvaluatedAt = evaluatedAt,
            OverallGrade = AnalysisGrade.A,
            MinimumGrade = AnalysisGrade.F,
            Completeness = AnalysisGradeCompleteness.Complete,
            LimitingDomain = AnalysisGradeDomain.Security,
            CommitHash = "9fd8b73e8",
            PipelineRunId = 3560,
            Domains =
            [
                Domain(AnalysisGradeDomain.Security, AnalysisGrade.A),
                Domain(AnalysisGradeDomain.Reliability, null),
                Domain(AnalysisGradeDomain.CodeQuality, AnalysisGrade.A),
                Domain(AnalysisGradeDomain.Architecture, null),
                Domain(AnalysisGradeDomain.Performance, null)
            ]
        };
        return new AnalysisEvaluation
        {
            Id = id,
            ProjectId = ProjectId,
            AnalysisReportId = id,
            PipelineRunId = 3560,
            Status = AnalysisGateStatus.Passed,
            Grade = AnalysisGrade.A,
            GradeCompleteness = AnalysisGradeCompleteness.Complete,
            GradeSnapshotJson = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            EvaluatedAt = evaluatedAt,
            CreatedAt = evaluatedAt
        };
    }

    [Fact]
    public async Task OnlyOpenFindings_CountInTheFindingsLine_AndNoFindingIsAnA()
    {
        Run(3100, _now.AddHours(-3), buildNumber: 340);
        Evaluate(3100, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddHours(-2));
        Release("1.5.31", ReleaseStatus.Deployed, runId: 3100, AnalysisGrade.A, deployable: true, blocking: 0);
        Finding(1, AnalysisSeverity.Critical, AnalysisFindingStatus.Accepted);
        Finding(2, AnalysisSeverity.High, AnalysisFindingStatus.Fixed);

        var grade = await GradeAsync();

        Assert.Equal(AnalysisGrade.A, grade!.OverallGrade);
        Assert.Equal(AnalysisGrade.A, grade.Findings!.Grade);
        Assert.Empty(grade.Reasons!);
    }

    [Fact]
    public async Task TheFindingsLine_NeverRaisesTheBuildGrade()
    {
        Run(3092, _now.AddHours(-3), buildNumber: 339);
        Evaluate(3092, AnalysisGrade.D, AnalysisGradeDomain.Security, _now.AddHours(-2));
        Finding(1, AnalysisSeverity.Low, AnalysisFindingStatus.Open);

        var grade = await GradeAsync();

        Assert.Equal(AnalysisGrade.D, grade!.OverallGrade);
        Assert.Equal(AnalysisGrade.B, grade.Findings!.Grade);
        Assert.Equal(AnalysisGradeReasonKind.LimitingDomain, Assert.Single(grade.Reasons!).Kind);
    }

    [Fact]
    public async Task WithoutAnyGradedRun_TheBuildGradeHasNoLetter_AndTheDeployedGradeStaysTheSeals()
    {
        Run(3100, _now.AddHours(-3), buildNumber: 340);
        Release("1.5.31", ReleaseStatus.Deployed, runId: 3100, AnalysisGrade.B, deployable: true, blocking: 0);
        Finding(1, AnalysisSeverity.Critical, AnalysisFindingStatus.Open);

        var grade = await GradeAsync();

        Assert.NotNull(grade);
        Assert.Null(grade.OverallGrade);
        Assert.Empty(grade.Reasons!);
        Assert.Equal(AnalysisGrade.B, grade.Qualification!.Grade);
    }

    [Fact]
    public async Task WithoutADeployedRelease_TheBuildGradeIsShown_AndTheDeployedGradeIsAnExplicitState_NotAnA()
    {
        Run(3100, _now.AddHours(-3), buildNumber: 340);
        Evaluate(3100, AnalysisGrade.B, AnalysisGradeDomain.Security, _now.AddHours(-2));
        Release("1.5.31", ReleaseStatus.Published, runId: 3100, AnalysisGrade.A, deployable: true, blocking: 0);

        var grade = await GradeAsync();

        Assert.NotNull(grade);
        Assert.Equal(AnalysisGrade.B, grade.OverallGrade);
        Assert.Equal(AnalysisQualificationState.NothingDeployed, grade.Qualification!.State);
        Assert.Null(grade.Qualification.Grade);
        Assert.Empty(grade.Qualification.Reasons);
    }

    [Fact]
    public async Task ADeployedReleaseWithoutASealedVerdict_HasNoDeployedLetter_AndSaysSo()
    {
        Run(3100, _now.AddHours(-3), buildNumber: 340);
        Evaluate(3100, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddHours(-2));
        Release("1.4.0", ReleaseStatus.Deployed, runId: 3100, assuranceGrade: null, deployable: null, blocking: null);

        var grade = await GradeAsync();

        Assert.NotNull(grade);
        Assert.Equal(AnalysisGrade.A, grade.OverallGrade);
        Assert.Equal(AnalysisQualificationState.DeployedWithoutVerdict, grade.Qualification!.State);
        Assert.Null(grade.Qualification.Grade);
        Assert.Equal("1.4.0", grade.Qualification.ReleaseVersion);
    }

    [Fact]
    public async Task ADeployedReleaseWithoutAVerdict_ShowsTheNewestEarlierVerdict_MarkedOldWithItsSource()
    {
        // Option B: nothing is sealed on the deployed 1.6.0, the newest known verdict (F, not deployable) is the
        // deployed grade, marked old with the release, run and date it comes from; an older B is not the one.
        Run(3000, _now.AddHours(-30), buildNumber: 300);
        Run(3092, _now.AddHours(-10), buildNumber: 339, series: "1.5", number: 30);
        Run(3100, _now.AddHours(-3), buildNumber: 340);
        Evaluate(3100, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddHours(-2));
        Release("1.5.29", ReleaseStatus.Superseded, runId: 3000, AnalysisGrade.B, deployable: true, blocking: 0);
        Release("0a0a0a", ReleaseStatus.Superseded, runId: 3092, AnalysisGrade.A, deployable: false, blocking: 2, commit: "76660953aaaa");
        Release("1.6.0", ReleaseStatus.Deployed, runId: 3100, assuranceGrade: null, deployable: null, blocking: null);

        var grade = await GradeAsync();

        Assert.NotNull(grade);
        Assert.Equal(AnalysisGrade.A, grade.OverallGrade);
        var qualification = grade.Qualification;
        Assert.NotNull(qualification);
        Assert.Equal(AnalysisQualificationState.DeployedLastKnownGrade, qualification.State);
        Assert.Equal(AnalysisGrade.F, qualification.Grade);
        // The known verdict was a refusal: the reason is NotDeployable with its blocking test count, not the bare
        // "seal without detail" a sealed letter without recorded reasons gets.
        var reason = Assert.Single(qualification.Reasons);
        Assert.Equal(AnalysisGradeReasonKind.NotDeployable, reason.Kind);
        Assert.Equal(2, reason.Count);
        Assert.Equal("1.6.0", qualification.ReleaseVersion);
        Assert.Equal("1.5.30", qualification.KnownReleaseVersion);
        Assert.NotNull(qualification.KnownAt);
        Assert.Equal(3092, qualification.PipelineRunId);
        Assert.Equal(339, qualification.PipelineRunNumber);
        Assert.Equal(2, qualification.BlockingTestCount);
    }

    [Fact]
    public async Task ASealedDeployedRelease_IsShownAsIs_NeverReplacedByAnEarlierVerdict()
    {
        Run(3000, _now.AddHours(-10), buildNumber: 300);
        Run(3100, _now.AddHours(-3), buildNumber: 340);
        Release("1.5.29", ReleaseStatus.Superseded, runId: 3000, AnalysisGrade.F, deployable: false, blocking: 1);
        Release("1.5.31", ReleaseStatus.Deployed, runId: 3100, AnalysisGrade.B, deployable: true, blocking: 0);

        var grade = await GradeAsync();

        Assert.Equal(AnalysisGrade.B, grade!.Qualification!.Grade);
        Assert.Equal(AnalysisQualificationState.DeployedSealed, grade.Qualification.State);
        Assert.Null(grade.Qualification.KnownReleaseVersion);
    }

    [Fact]
    public async Task ADeployedReleaseWithoutAVerdict_AndNoEarlierVerdict_HasNoDeployedGrade_NotAnInventedOne()
    {
        Run(3000, _now.AddHours(-10), buildNumber: 300);
        Run(3100, _now.AddHours(-3), buildNumber: 340);
        Evaluate(3100, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddHours(-2));
        Release("1.3.0", ReleaseStatus.Superseded, runId: 3000, assuranceGrade: null, deployable: null, blocking: null);
        Release("1.4.0", ReleaseStatus.Deployed, runId: 3100, assuranceGrade: null, deployable: null, blocking: null);

        var grade = await GradeAsync();

        Assert.NotNull(grade);
        Assert.Null(grade.Qualification!.Grade);
        Assert.Equal(AnalysisQualificationState.DeployedWithoutVerdict, grade.Qualification.State);
        Assert.Null(grade.Qualification.KnownReleaseVersion);
    }

    [Fact]
    public async Task ANewerRejectedCandidate_NeverReplacesTheDeployedReleaseVerdict()
    {
        Run(3000, _now.AddHours(-10), buildNumber: 300);
        Evaluate(3000, AnalysisGrade.B, AnalysisGradeDomain.Security, _now.AddHours(-9));
        Release("1.5.29", ReleaseStatus.Deployed, runId: 3000, AnalysisGrade.B, deployable: true, blocking: 0);
        Run(3092, _now.AddHours(-3), buildNumber: 339);
        Evaluate(3092, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddHours(-2));
        Release("1.5.30", ReleaseStatus.Published, runId: 3092, AnalysisGrade.F, deployable: false, blocking: 3);

        var grade = await GradeAsync();

        Assert.NotNull(grade);
        Assert.Equal(AnalysisGrade.B, grade.Qualification!.Grade);
        Assert.Equal("1.5.29", grade.Qualification.ReleaseVersion);
        // The build grade is the newest run's, the deployed one stays the deployed release's.
        Assert.Equal(AnalysisGrade.A, grade.OverallGrade);
        Assert.Equal(3092, grade.PipelineRunId);
    }

    [Fact]
    public async Task ASupersededRelease_IsNotTheDeployedOne()
    {
        Run(3000, _now.AddHours(-10), buildNumber: 300);
        Run(3100, _now.AddHours(-3), buildNumber: 340);
        Evaluate(3100, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddHours(-2));
        Release("1.5.29", ReleaseStatus.Superseded, runId: 3000, AnalysisGrade.F, deployable: false, blocking: 1);
        Release("1.5.31", ReleaseStatus.Deployed, runId: 3100, AnalysisGrade.A, deployable: true, blocking: 0);

        var grade = await GradeAsync();

        Assert.Equal(AnalysisGrade.A, grade!.Qualification!.Grade);
        Assert.Equal("1.5.31", grade.Qualification.ReleaseVersion);
    }

    [Fact]
    public async Task ADeployedReleaseSealedF_WithoutAnyAnalysisGrade_StillHasTheDeployedF()
    {
        Run(3092, _now.AddHours(-3), buildNumber: 339);
        Release("1.5.30", ReleaseStatus.Deployed, runId: 3092, AnalysisGrade.F, deployable: false, blocking: 2);

        var grade = await GradeAsync();

        Assert.NotNull(grade);
        Assert.Null(grade.OverallGrade);
        Assert.Equal(AnalysisGrade.F, grade.Qualification!.Grade);
        Assert.DoesNotContain(grade.Domains, domain => domain.Grade.HasValue);
    }

    [Fact]
    public async Task TheProjectList_TheProjectDetail_AndTheQualityPage_ShowTheSameBuildGrade_ForEveryProjectOfTheList()
    {
        // The list shows a batch of projects at once, the Quality page one project: the same build grade in all three
        // reads, for each project of the batch, whatever the batch holds. Real grade reader, real data: no double.
        const int otherProjectId = 6;
        _db.Projects.Add(new Project { Id = otherProjectId, Name = "Other", Description = "d", DefaultBranch = "develop" });
        Run(3092, _now.AddHours(-3), buildNumber: 339);
        Evaluate(3092, AnalysisGrade.D, AnalysisGradeDomain.Security, _now.AddHours(-2));
        Release("1.5.30", ReleaseStatus.Deployed, runId: 3092, AnalysisGrade.A, deployable: false, blocking: 2);
        _db.PipelineRuns.Add(new PipelineRun { Id = 4000, PipelineId = 2, Status = PipelineStatus.Success, StartedAt = _now.AddHours(-1) });
        _db.AnalysisEvaluations.Add(OtherProjectEvaluation(otherProjectId, 4000));
        await _db.SaveChangesAsync(Ct);
        var repository = new Aetheus.Back.Components.Projects.ProjectRepository(_db, new ProjectAnalysisGradeRepository(_db));

        var list = await repository.GetProjectListInsightsAsync([ProjectId, otherProjectId], _now.AddMinutes(-5), Ct);
        foreach (var projectId in new[] { ProjectId, otherProjectId })
        {
            var detail = await repository.GetLatestGateGradeAsync(projectId, Ct);
            var quality = (await new AnalysisProjectSummaryRepository(_db).GetAsync(projectId, Ct)).Grade;

            Assert.Equal(quality?.OverallGrade, list[projectId].LatestGateGrade);
            Assert.Equal(quality?.OverallGrade, detail?.OverallGrade);
        }
        Assert.Equal(AnalysisGrade.D, list[ProjectId].LatestGateGrade);
        Assert.Equal(AnalysisGrade.A, list[otherProjectId].LatestGateGrade);
    }

    // D18-25: the one grade of the dashboard project table, through the real list read: deployed, else candidate, else quality, else none.
    private async Task<Aetheus.Back.Components.Projects.ProjectListInsight> InsightAsync()
    {
        await _db.SaveChangesAsync(Ct);
        var repository = new Aetheus.Back.Components.Projects.ProjectRepository(_db, new ProjectAnalysisGradeRepository(_db));
        return (await repository.GetProjectListInsightsAsync([ProjectId], _now.AddMinutes(-5), Ct))[ProjectId];
    }

    [Fact]
    public async Task D18_25_TheListGrade_IsTheDeployedGrade_WhenTheDeployedReleaseIsSealed_EvenWithACandidateAndAQualityGrade()
    {
        Run(3238, _now.AddDays(-3), buildNumber: 6);
        Release("c-deployed", ReleaseStatus.Deployed, runId: 3238, AnalysisGrade.C, deployable: true, blocking: 0);
        Run(3300, _now.AddDays(-1), buildNumber: 7);
        Release("c-candidate", ReleaseStatus.Published, runId: 3300, AnalysisGrade.B, deployable: true, blocking: 0);
        Evaluate(3300, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddHours(-20));

        var insight = await InsightAsync();

        Assert.Equal(AnalysisGrade.C, insight.LatestGrade);
        Assert.Equal(ProjectGradeSource.Deployed, insight.LatestGradeSource);
        Assert.Equal(AnalysisGrade.A, insight.LatestGateGrade);
    }

    [Fact]
    public async Task D18_25_TheListGrade_IsFWithTheDeployedSource_WhenTheSealRefusedTheDeployedRelease()
    {
        Run(3092, _now.AddHours(-3), buildNumber: 339);
        Evaluate(3092, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddHours(-2));
        Release("1.5.30", ReleaseStatus.Deployed, runId: 3092, AnalysisGrade.A, deployable: false, blocking: 2);

        var insight = await InsightAsync();

        Assert.Equal(AnalysisGrade.F, insight.LatestGrade);
        Assert.Equal(ProjectGradeSource.Deployed, insight.LatestGradeSource);
    }

    [Fact]
    public async Task D18_25_TheListGrade_IsTheCandidateGrade_WhenNothingIsDeployed_EvenWithAQualityGrade()
    {
        Run(3300, _now.AddDays(-1), buildNumber: 7);
        Release("c-candidate", ReleaseStatus.Published, runId: 3300, AnalysisGrade.B, deployable: true, blocking: 0);
        Evaluate(3300, AnalysisGrade.D, AnalysisGradeDomain.Security, _now.AddHours(-20));

        var insight = await InsightAsync();

        Assert.Equal(AnalysisGrade.B, insight.LatestGrade);
        Assert.Equal(ProjectGradeSource.Candidate, insight.LatestGradeSource);
        Assert.Equal(AnalysisGrade.D, insight.LatestGateGrade);
    }

    [Fact]
    public async Task D18_25_TheListGrade_IsTheQualityGrade_WhenThereIsNoDeployedNorCandidateVerdict()
    {
        Run(3300, _now.AddDays(-1), buildNumber: 7);
        Evaluate(3300, AnalysisGrade.D, AnalysisGradeDomain.Security, _now.AddHours(-20));

        var insight = await InsightAsync();

        Assert.Equal(AnalysisGrade.D, insight.LatestGrade);
        Assert.Equal(ProjectGradeSource.Quality, insight.LatestGradeSource);
    }

    [Fact]
    public async Task D18_25_TheListGrade_FallsThroughAnUnsealedDeployedRelease_ToTheCandidateGrade()
    {
        // The deployed release carries no sealed verdict: it has no grade of its own, so the next source answers.
        Run(3238, _now.AddDays(-3), buildNumber: 6);
        Release("c-deployed", ReleaseStatus.Deployed, runId: 3238, assuranceGrade: null, deployable: null, blocking: null);
        Run(3300, _now.AddDays(-1), buildNumber: 7);
        Release("c-candidate", ReleaseStatus.Published, runId: 3300, AnalysisGrade.B, deployable: true, blocking: 0);

        var insight = await InsightAsync();

        Assert.Equal(AnalysisGrade.B, insight.LatestGrade);
        Assert.Equal(ProjectGradeSource.Candidate, insight.LatestGradeSource);
    }

    [Fact]
    public async Task D18_25_AnOldPublishedRelease_OvertakenByALaterDeployedOne_IsNotACandidate()
    {
        Run(3200, _now.AddDays(-5), buildNumber: 5);
        Release("c-old-published", ReleaseStatus.Published, runId: 3200, AnalysisGrade.B, deployable: true, blocking: 0);
        Run(3238, _now.AddDays(-3), buildNumber: 6);
        Release("c-deployed", ReleaseStatus.Deployed, runId: 3238, assuranceGrade: null, deployable: null, blocking: null);

        var insight = await InsightAsync();

        Assert.Null(insight.LatestGrade);
        Assert.Null(insight.LatestGradeSource);
    }

    [Fact]
    public async Task D18_25_AProjectNeverGradedAndNeverReleased_HasNoListGrade_AndNoSource()
    {
        var insight = await InsightAsync();

        Assert.Null(insight.LatestGrade);
        Assert.Null(insight.LatestGradeSource);
    }

    [Fact]
    public async Task AProjectNeverGradedAndNeverDeployed_HasNoGradeAtAll()
    {
        Assert.Null(await GradeAsync());
    }

    [Fact]
    public async Task TheApplicationVersion_IsTheOneTheDeployedReleaseRunAllocated()
    {
        Run(3092, _now.AddHours(-3), buildNumber: 339, series: "1.5", number: 30);
        Release("0f0f0f", ReleaseStatus.Deployed, runId: 3092, AnalysisGrade.B, deployable: true, blocking: 0);

        var grade = await GradeAsync();

        Assert.Equal("1.5.30", grade!.Qualification!.ReleaseVersion);
    }

    // The reported case (production, project 1): findings closed as Mitigated must give the same, current grade to the
    // menu (the portfolio summary), the project overview (the project detail) and the Quality page (the summary).
    [Fact]
    public async Task AfterTheOpenFindingsAreMitigated_TheMenuTheOverviewAndTheQualityPageAgree_OnA()
    {
        Run(3100, _now.AddHours(-3), buildNumber: 345);
        Evaluate(3100, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddHours(-2));
        Release("1.6.5", ReleaseStatus.Deployed, runId: 3100, AnalysisGrade.A, deployable: true, blocking: 0);
        Finding(1, AnalysisSeverity.Medium, AnalysisFindingStatus.Open);
        // The portfolio (menu) query joins the project's organization.
        var organization = new Organization { Id = 1, Name = "Org", Slug = "org" };
        _db.Organizations.Add(organization);
        _db.Projects.Local.Single(project => project.Id == ProjectId).Organization = organization;
        await _db.SaveChangesAsync(Ct);
        var repository = new Aetheus.Back.Components.Projects.ProjectRepository(_db, new ProjectAnalysisGradeRepository(_db));

        async Task<(AnalysisGrade? Menu, AnalysisGrade? Overview, AnalysisGrade? Quality)> ReadAllAsync() => (
            (await new AnalysisPortfolioProjectRepository(_db).GetAsync([ProjectId], Ct)).Single().Grade?.OverallGrade,
            (await repository.GetLatestGateGradeAsync(ProjectId, Ct))?.OverallGrade,
            (await new AnalysisProjectSummaryRepository(_db).GetAsync(ProjectId, Ct)).Grade?.OverallGrade);

        var before = await ReadAllAsync();
        Assert.Equal((AnalysisGrade.B, AnalysisGrade.B, AnalysisGrade.B), before);

        _db.AnalysisFindings.Single(finding => finding.Id == 1).Status = AnalysisFindingStatus.Mitigated;
        await _db.SaveChangesAsync(Ct);

        Assert.Equal((AnalysisGrade.A, AnalysisGrade.A, AnalysisGrade.A), await ReadAllAsync());
    }

    [Fact]
    public async Task TheRunPipeline_IsReadByTheProjectRepository_ForTheRunLinks()
    {
        _db.Pipelines.Add(new Pipeline { Id = 1, Name = "Candidate", ProjectId = ProjectId, YamlDefinition = "yaml" });
        Run(3100, _now.AddHours(-3), buildNumber: 345);
        await _db.SaveChangesAsync(Ct);
        var repository = new Aetheus.Back.Components.Projects.ProjectRepository(_db, new ProjectAnalysisGradeRepository(_db));

        var pipeline = await repository.GetRunPipelineAsync(3100, Ct);

        Assert.Equal(new Aetheus.Back.Components.Projects.RunPipelineRef(1, "Candidate"), pipeline);
        Assert.Null(await repository.GetRunPipelineAsync(999, Ct));
    }

    // R-24: no grade below A is ever produced without a reason, whatever the build analysis, the seal and the findings.
    [Theory]
    [MemberData(nameof(EveryGradeAndSeal))]
    public void R24_AGradeBelowA_IsNeverProducedWithoutAReason(
        AnalysisGrade? buildGrade, AnalysisGradeDomain? limitingDomain, AnalysisGrade? sealGrade, bool? deployable, int criticalFindings)
    {
        var release = new DeployedRelease(
            ProjectId, 1, "1.0.0", null, sealGrade, deployable, null, 10, 3, Reasons: []);
        var analysis = buildGrade is null
            ? null
            : new AnalysisGradeSummaryDto { OverallGrade = buildGrade, LimitingDomain = limitingDomain, PipelineRunId = 20 };

        var qualification = AnalysisDeployedQualification.Qualify(release);
        var composed = AnalysisDeployedQualification.Compose(
            analysis, qualification, new AnalysisGradeFindingCountsDto { Critical = criticalFindings }, AnalysisFindingsGrade.AetheusScale);

        if (qualification.Grade is { } deployed && deployed != AnalysisGrade.A)
            Assert.NotEmpty(qualification.Reasons);
        if (composed?.OverallGrade is { } build && build != AnalysisGrade.A)
            Assert.NotEmpty(composed.Reasons!);
        if (composed?.OverallGrade is null or AnalysisGrade.A)
            Assert.Empty(composed?.Reasons ?? []);
    }

    public static TheoryData<AnalysisGrade?, AnalysisGradeDomain?, AnalysisGrade?, bool?, int> EveryGradeAndSeal()
    {
        var data = new TheoryData<AnalysisGrade?, AnalysisGradeDomain?, AnalysisGrade?, bool?, int>();
        AnalysisGrade?[] grades = [null, .. Enum.GetValues<AnalysisGrade>().Cast<AnalysisGrade?>()];
        foreach (var build in grades)
            foreach (var sealGrade in grades)
                foreach (var deployable in new bool?[] { null, true, false })
                    foreach (var domain in new AnalysisGradeDomain?[] { null, AnalysisGradeDomain.Security })
                        foreach (var findings in new[] { 0, 2 })
                            data.Add(build, domain, sealGrade, deployable, findings);
        return data;
    }

    private void Finding(int id, AnalysisSeverity severity, AnalysisFindingStatus status) =>
        _db.AnalysisFindings.Add(new AnalysisFinding
        {
            Id = id,
            OrganizationId = 1,
            ProjectId = ProjectId,
            Fingerprint = $"fp-{id}",
            RuleId = "rule",
            Category = AnalysisCategory.Dependencies,
            Severity = severity,
            Status = status,
            Title = "finding",
            Message = "message"
        });

    // The engine lists every domain; the tests read the ones they graded.
    private static AnalysisGrade? DomainGrade(AnalysisGradeSummaryDto grade, AnalysisGradeDomain domain) =>
        grade.Domains.Single(candidate => candidate.Domain == domain).Grade;

    private void Run(
        int runId, DateTime startedAt, int buildNumber, string? series = null, int? number = null,
        PipelineStatus status = PipelineStatus.Success, int? parentRunId = null)
    {
        _db.PipelineRuns.Add(new PipelineRun
        {
            Id = runId,
            PipelineId = 1,
            Status = status,
            StartedAt = startedAt,
            BuildNumber = buildNumber,
            ReleaseSeries = series,
            ReleaseNumber = number
        });
        if (parentRunId is { } parent)
            _db.PipelineStepRuns.Add(new PipelineStepRun
            {
                Id = _nextId++,
                PipelineRunId = parent,
                StageName = "NightlyQA",
                StepName = "trigger",
                Status = TaskExecutionStatus.Success,
                TriggeredRunId = runId
            });
    }

    private void Release(
        string version, ReleaseStatus status, int runId, AnalysisGrade? assuranceGrade, bool? deployable, int? blocking,
        string? commit = null, IReadOnlyCollection<AnalysisGradeReasonDto>? reasons = null) =>
        _db.Releases.Add(new Release
        {
            Id = _nextId++,
            ProjectId = ProjectId,
            Version = version,
            Status = status,
            PipelineRunId = runId,
            CreatedByPipelineRunId = runId,
            CommitHash = commit,
            PublishedAt = _now.AddMinutes(_nextId),
            AssuranceGrade = assuranceGrade,
            Deployable = deployable,
            BlockingTestCount = blocking,
            AssuranceReasonsJson = AnalysisGradeReasonsJson.Serialize(reasons ?? [])
        });

    private void Evaluate(int runId, AnalysisGrade grade, AnalysisGradeDomain domain, DateTime evaluatedAt) =>
        _db.AnalysisEvaluations.Add(Evaluation(ProjectId, runId, grade, domain, evaluatedAt, _nextId++));

    private AnalysisEvaluation OtherProjectEvaluation(int projectId, int runId) =>
        Evaluation(projectId, runId, AnalysisGrade.A, AnalysisGradeDomain.Security, _now.AddMinutes(-30), _nextId++);

    private static AnalysisEvaluation Evaluation(
        int projectId, int runId, AnalysisGrade grade, AnalysisGradeDomain domain, DateTime evaluatedAt, int id)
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
        var snapshot = new AnalysisGradeSummaryDto
        {
            EvaluatedAt = evaluatedAt,
            OverallGrade = grade,
            Completeness = AnalysisGradeCompleteness.Complete,
            Domains =
            [
                new AnalysisGradeDomainDto
                {
                    Domain = domain,
                    Grade = grade,
                    Required = true,
                    Completeness = AnalysisGradeCompleteness.Complete,
                    EvaluatedAt = evaluatedAt,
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
                }
            ]
        };
        return new AnalysisEvaluation
        {
            Id = id,
            ProjectId = projectId,
            AnalysisReportId = id,
            PipelineRunId = runId,
            Status = AnalysisGateStatus.Passed,
            Grade = grade,
            GradeCompleteness = AnalysisGradeCompleteness.Complete,
            GradeSnapshotJson = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            EvaluatedAt = evaluatedAt,
            CreatedAt = evaluatedAt
        };
    }
}
