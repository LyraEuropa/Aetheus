// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Components.Projects;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Projects;

/// <summary>The read-only project status API: composition of the set-based reads, the explicit nulls for what the
/// platform does not know, and the <c>?runs=</c> clamp.</summary>
public sealed class ProjectStatusServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 23, 10, 0, 0, TimeSpan.Zero);
    private readonly IProjectStatusRepository _repository = Substitute.For<IProjectStatusRepository>();
    private readonly IProjectAnalysisGradeReader _grades = Substitute.For<IProjectAnalysisGradeReader>();

    public ProjectStatusServiceTests()
    {
        _repository.GetRecentRunsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, List<ProjectStatusRunDto>>());
        _repository.GetDeployedReleasesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, ProjectStatusDeployedRelease>());
        _repository.GetVulnerabilitiesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, ProjectStatusVulnerabilityRow>());
        _grades.GetGradesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, AnalysisGradeSummaryDto>());
    }

    private ProjectStatusService Service() => new(_repository, _grades, new FakeTimeProvider(Now));

    private void Projects(params ProjectStatusProjectRow[] rows) =>
        _repository.GetProjectsAsync(Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(rows.ToList());

    private static ProjectStatusProjectRow Row(int id, bool analysed = false, string? url = null) =>
        new(id, $"P{id}", url, analysed, 1, 2, 3, 4, 5);

    [Fact]
    public async Task AProjectThePlatformKnowsNothingAbout_HasExplicitNulls_NotZeroedPlaceholders()
    {
        Projects(Row(1));

        var status = Assert.Single(await Service().GetStatusesAsync(null, null, TestContext.Current.CancellationToken));

        Assert.Equal(1, status.Id);
        Assert.Null(status.RepositoryUrl);
        Assert.Null(status.LastDeployment);
        Assert.Null(status.Findings);
        Assert.Null(status.Vulnerabilities);
        Assert.Empty(status.RecentRuns);
        Assert.Equal(Now.UtcDateTime, status.GeneratedAt);
    }

    [Fact]
    public async Task TheReadsAreComposedPerProject_EachOnceForTheWholeList()
    {
        Projects(Row(1, analysed: true), Row(2));
        var run = new ProjectStatusRunDto { RunId = 40, RunNumber = 7, PipelineName = "ci", Status = PipelineStatus.Success };
        _repository.GetRecentRunsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, List<ProjectStatusRunDto>> { [2] = [run] });
        _repository.GetDeployedReleasesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, ProjectStatusDeployedRelease>
            {
                [1] = new(1, "1.0.12", "abc123", 50, 9, "deploy", PipelineStatus.Success, Now.UtcDateTime.AddHours(-1),
                    Now.UtcDateTime, "def456", "1.5", 26)
            });
        _grades.GetGradesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, AnalysisGradeSummaryDto>
            {
                [1] = new()
                {
                    OverallGrade = AnalysisGrade.B,
                    MinimumGrade = AnalysisGrade.C,
                    Qualification = new AnalysisQualificationDto { Grade = AnalysisGrade.A },
                    Domains = [new AnalysisGradeDomainDto { Domain = AnalysisGradeDomain.Security, Grade = AnalysisGrade.B, Required = true }]
                }
            });

        var statuses = await Service().GetStatusesAsync([1, 2], 5, TestContext.Current.CancellationToken);

        Assert.Equal([1, 2], statuses.Select(status => status.Id));
        var first = statuses[0];
        Assert.Equal(50, first.LastDeployment!.RunId);
        Assert.Equal("deploy", first.LastDeployment.PipelineName);
        Assert.Equal("1.5.26", first.LastDeployment.Version); // the application version wins over the release version
        Assert.Equal("abc123", first.LastDeployment.CommitSha); // the release's commit wins over the deploy run's
        Assert.Equal(1, first.Findings!.Critical);
        Assert.Equal(5, first.Findings.Info);
        Assert.Equal(AnalysisGrade.B, first.Findings.Grade!.OverallGrade);
        Assert.Equal(AnalysisGrade.C, first.Findings.Grade.MinimumGrade);
        Assert.Equal(AnalysisGrade.A, first.Findings.Grade.DeployedGrade);
        var domain = Assert.Single(first.Findings.Grade.Domains);
        Assert.Equal(AnalysisGradeDomain.Security, domain.Domain);
        Assert.True(domain.Required);
        Assert.Equal(40, Assert.Single(statuses[1].RecentRuns).RunId);
        Assert.Null(statuses[1].Findings);

        await _repository.Received(1).GetRecentRunsAsync(
            Arg.Is<IReadOnlyCollection<int>>(ids => ids.SequenceEqual(new[] { 1, 2 })), 5, Arg.Any<CancellationToken>());
        await _repository.Received(1).GetDeployedReleasesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>());
        await _repository.Received(1).GetVulnerabilitiesAsync(Arg.Any<IReadOnlyCollection<int>>(), 5, Arg.Any<CancellationToken>());
        await _grades.Received(1).GetGradesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheReadableProjects_AreHandedToTheRepository_AndNothingElseIsReadWhenNoneIsReadable()
    {
        Projects();

        var statuses = await Service().GetStatusesAsync([3, 4], null, TestContext.Current.CancellationToken);

        Assert.Empty(statuses);
        await _repository.Received(1).GetProjectsAsync(
            Arg.Is<IReadOnlyCollection<int>?>(ids => ids != null && ids.SequenceEqual(new[] { 3, 4 })), null, Arg.Any<CancellationToken>());
        await _repository.DidNotReceive().GetRecentRunsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _grades.DidNotReceive().GetGradesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OneProject_IsReadByItsId_AndAnUnknownOneIsNull()
    {
        Projects();

        Assert.Null(await Service().GetStatusAsync(9, null, TestContext.Current.CancellationToken));
        await _repository.Received(1).GetProjectsAsync(null, 9, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null, 10)]
    [InlineData(0, 1)]
    [InlineData(-4, 1)]
    [InlineData(1, 1)]
    [InlineData(25, 25)]
    [InlineData(50, 50)]
    [InlineData(51, 50)]
    [InlineData(int.MaxValue, 50)]
    public async Task TheRunsQuery_DefaultsToTen_AndIsClampedToOneToFifty(int? requested, int expected)
    {
        Projects(Row(1));

        await Service().GetStatusesAsync(null, requested, TestContext.Current.CancellationToken);

        await _repository.Received(1).GetRecentRunsAsync(Arg.Any<IReadOnlyCollection<int>>(), expected, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("https://git.example.com/org/repo.git", "https://git.example.com/org/repo.git")]
    [InlineData("https://user:s3cret@git.example.com/org/repo.git", "https://git.example.com/org/repo.git")]
    [InlineData("https://git.example.com/org/repo?access_token=abc#x", "https://git.example.com/org/repo")]
    [InlineData("file:///srv/git/repo", null)]
    [InlineData("C:\\repos\\app", null)]
    [InlineData("git@github.com:org/repo.git", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void TheRepositoryUrl_NeverCarriesCredentialsOrALocalPath(string? declared, string? expected) =>
        Assert.Equal(expected, ProjectStatusService.PublicRepositoryUrl(declared));

    [Fact]
    public void ADeploymentWhoseRunWasPurged_KeepsTheReleaseFacts_AndLeavesTheRunNull()
    {
        var deployment = ProjectStatusService.Deployment(
            new ProjectStatusDeployedRelease(1, "2.0.3", null, null, null, null, null, null, null, null, null, null));

        Assert.Null(deployment.RunId);
        Assert.Null(deployment.PipelineName);
        Assert.Null(deployment.Status);
        Assert.Null(deployment.StartedAt);
        Assert.Null(deployment.CommitSha);
        Assert.Equal("2.0.3", deployment.Version);
    }

    [Fact]
    public void AnAnalysedProjectWithoutGrade_HasCountsAndANullGrade()
    {
        var findings = ProjectStatusService.Findings(Row(1, analysed: true), null);

        Assert.NotNull(findings);
        Assert.Equal(2, findings.High);
        Assert.Null(findings.Grade);
    }

    /// <summary>R-94 (prod, Ikeiros): every required domain is A, no limiting domain, yet the build grade is D because
    /// 24 open high findings (the vulnerability watch's CVE on the base image) grade the findings line D (R-7). The
    /// status must name that reason instead of leaving the D unexplained.</summary>
    [Fact]
    public void ABuildGradeLoweredByOpenFindings_NamesTheFindingsGradeAndTheReason()
    {
        var allA = new AnalysisGradeSummaryDto
        {
            OverallGrade = AnalysisGrade.A,
            MinimumGrade = AnalysisGrade.F,
            Completeness = AnalysisGradeCompleteness.Complete,
            Domains = [new AnalysisGradeDomainDto { Domain = AnalysisGradeDomain.Security, Grade = AnalysisGrade.A, Required = true }]
        };
        var composed = AnalysisDeployedQualification.Compose(
            allA, new AnalysisQualificationDto { Grade = AnalysisGrade.A }, new AnalysisGradeFindingCountsDto { High = 24 },
            AnalysisFindingsGrade.AetheusScale);

        var grade = ProjectStatusService.Findings(Row(39, analysed: true), composed)!.Grade!;

        Assert.Equal(AnalysisGrade.D, grade.OverallGrade);
        Assert.Null(grade.LimitingDomain);
        Assert.Equal(AnalysisGrade.D, grade.FindingsGrade);
        var reason = Assert.Single(grade.Reasons);
        Assert.Equal(AnalysisGradeReasonKind.OpenFindings, reason.Kind);
        Assert.Equal(AnalysisGrade.D, reason.Grade);
        Assert.Equal(24, reason.Count);
    }

    /// <summary>R-66 (option A): the counts are the grade's findings line, the open findings of the graded branch
    /// (plus those without branch), not every open finding of the project.</summary>
    [Fact]
    public void TheCounts_AreThoseOfTheGradedBranch_LikeTheGrade()
    {
        var graded = AnalysisDeployedQualification.Compose(
            new AnalysisGradeSummaryDto { OverallGrade = AnalysisGrade.A }, new AnalysisQualificationDto(),
            new AnalysisGradeFindingCountsDto { Medium = 1 }, AnalysisFindingsGrade.AetheusScale);

        var findings = ProjectStatusService.Findings(Row(1, analysed: true), graded)!;

        Assert.Equal(0, findings.Critical);
        Assert.Equal(0, findings.High);
        Assert.Equal(1, findings.Medium);
        Assert.Equal(0, findings.Low);
        Assert.Equal(0, findings.Info);
        Assert.Equal(AnalysisGrade.B, findings.Grade!.OverallGrade);
    }

    [Fact]
    public void ABuildGradeSetByADomain_NamesThatDomainAsItsReason_AndAnAHasNoReason()
    {
        var architectureC = new AnalysisGradeSummaryDto { OverallGrade = AnalysisGrade.C, LimitingDomain = AnalysisGradeDomain.Architecture };
        var limited = AnalysisDeployedQualification.Compose(
            architectureC, new AnalysisQualificationDto(), new AnalysisGradeFindingCountsDto { Medium = 10 },
            AnalysisFindingsGrade.AetheusScale);
        var clean = AnalysisDeployedQualification.Compose(
            new AnalysisGradeSummaryDto { OverallGrade = AnalysisGrade.A }, new AnalysisQualificationDto(), new AnalysisGradeFindingCountsDto(),
            AnalysisFindingsGrade.AetheusScale);

        var limitedGrade = ProjectStatusService.Findings(Row(35, analysed: true), limited)!.Grade!;
        var cleanGrade = ProjectStatusService.Findings(Row(1, analysed: true), clean)!.Grade!;

        Assert.Equal(AnalysisGrade.C, limitedGrade.FindingsGrade);
        var reason = Assert.Single(limitedGrade.Reasons);
        Assert.Equal(AnalysisGradeReasonKind.LimitingDomain, reason.Kind);
        Assert.Equal(nameof(AnalysisGradeDomain.Architecture), reason.Subject);
        Assert.Equal(AnalysisGrade.A, cleanGrade.FindingsGrade);
        Assert.Empty(cleanGrade.Reasons);
    }

    [Fact]
    public void TheVulnerabilityWatch_IsNullOnlyWhenItNeverInventoriedTheProject()
    {
        Assert.Null(ProjectStatusService.Vulnerabilities(new ProjectStatusVulnerabilityRow(1, false, 0, 0, 0, 0, 0, [])));

        var clean = ProjectStatusService.Vulnerabilities(new ProjectStatusVulnerabilityRow(1, true, 0, 0, 0, 0, 0, []));
        Assert.NotNull(clean);
        Assert.Equal(0, clean.Total);

        var item = new ProjectStatusVulnerabilityDto { Id = "GHSA-1", Package = "lodash", Severity = AnalysisSeverity.High };
        var open = ProjectStatusService.Vulnerabilities(new ProjectStatusVulnerabilityRow(1, true, 1, 0, 1, 0, 0, [item]));
        Assert.Equal(1, open!.High);
        Assert.Equal("GHSA-1", Assert.Single(open.Top).Id);
    }
}
