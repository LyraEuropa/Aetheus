// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Projects;

/// <summary>The one grade the dashboard project table shows for a project (<see cref="ProjectDto.LatestGrade"/>), picked among
/// the platform's own grades, never a new scale: the sealed grade of the deployed release ("Note déployée"), else the sealed
/// grade of the newest candidate release, else the build grade ("Note build", the quality analysis). A project with none has no
/// grade at all.</summary>
internal static class ProjectLatestGrade
{
    /// <summary>The first grade that exists in the order deployed, candidate, quality, with the source it comes from.</summary>
    internal static (AnalysisGrade Grade, ProjectGradeSource Source)? Resolve(
        AnalysisGrade? deployed, AnalysisGrade? candidate, AnalysisGrade? quality)
    {
        if (deployed is { } deployedGrade) return (deployedGrade, ProjectGradeSource.Deployed);
        if (candidate is { } candidateGrade) return (candidateGrade, ProjectGradeSource.Candidate);
        if (quality is { } qualityGrade) return (qualityGrade, ProjectGradeSource.Quality);
        return null;
    }

    /// <summary>The deployed release's own grade: its seal's letter, or F when the seal refused it. The last known letter of an
    /// earlier release (shown "old" on the project page) is not the deployed release's grade, so it does not count here.</summary>
    internal static AnalysisGrade? DeployedGradeOf(AnalysisQualificationDto? qualification) =>
        qualification is { State: AnalysisQualificationState.DeployedSealed or AnalysisQualificationState.DeployedNotDeployable }
            ? qualification.Grade
            : null;

    /// <summary>The sealed grade of a project's newest candidate release (its newest <see cref="ReleaseStatus.Published"/>
    /// release that no later deployed or superseded release has overtaken, chosen by the project list query): F when its seal
    /// refused it, its letter when it carries one, null when it carries no verdict.</summary>
    internal static AnalysisGrade? CandidateGradeOf(bool? deployable, AnalysisGrade? assuranceGrade) =>
        deployable == false ? AnalysisGrade.F : assuranceGrade;
}
