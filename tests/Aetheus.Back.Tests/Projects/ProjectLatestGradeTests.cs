// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Projects;

namespace Aetheus.Back.Tests.Projects;

/// <summary>D18-25: the one grade of the dashboard project table: the deployed release's grade, else the newest candidate's,
/// else the build (quality) grade, else none. The source it comes from travels with it.</summary>
public sealed class ProjectLatestGradeTests
{
    [Theory]
    [InlineData(AnalysisGrade.A, AnalysisGrade.B, AnalysisGrade.C, AnalysisGrade.A, ProjectGradeSource.Deployed)]
    [InlineData(AnalysisGrade.F, AnalysisGrade.A, AnalysisGrade.A, AnalysisGrade.F, ProjectGradeSource.Deployed)]
    [InlineData(null, AnalysisGrade.B, AnalysisGrade.C, AnalysisGrade.B, ProjectGradeSource.Candidate)]
    [InlineData(null, null, AnalysisGrade.D, AnalysisGrade.D, ProjectGradeSource.Quality)]
    public void Resolve_PicksTheFirstGradeThatExists_InTheOrderDeployedCandidateQuality(
        AnalysisGrade? deployed, AnalysisGrade? candidate, AnalysisGrade? quality, AnalysisGrade expected, ProjectGradeSource source)
    {
        var resolved = ProjectLatestGrade.Resolve(deployed, candidate, quality);

        Assert.Equal((expected, source), resolved);
    }

    [Fact]
    public void Resolve_HasNoGrade_WhenNoneOfTheThreeExists_NeverAMadeUpLetter() =>
        Assert.Null(ProjectLatestGrade.Resolve(null, null, null));

    [Theory]
    [InlineData(AnalysisQualificationState.DeployedSealed, true)]
    [InlineData(AnalysisQualificationState.DeployedNotDeployable, true)]
    [InlineData(AnalysisQualificationState.DeployedLastKnownGrade, false)]
    [InlineData(AnalysisQualificationState.DeployedWithoutVerdict, false)]
    [InlineData(AnalysisQualificationState.NothingDeployed, false)]
    public void DeployedGradeOf_CountsOnlyTheDeployedReleasesOwnVerdict(AnalysisQualificationState state, bool counts)
    {
        var qualification = new AnalysisQualificationDto { State = state, Grade = AnalysisGrade.C };

        Assert.Equal(counts ? AnalysisGrade.C : null, ProjectLatestGrade.DeployedGradeOf(qualification));
    }

    [Fact]
    public void DeployedGradeOf_IsNull_WithoutAQualification() =>
        Assert.Null(ProjectLatestGrade.DeployedGradeOf(null));
}
