// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Projects;

/// <summary>Where the single grade a project list row shows (<see cref="ProjectDto.LatestGrade"/>) comes from, in the
/// order the platform prefers: the sealed verdict of the deployed release, else the sealed verdict of the newest
/// candidate release, else the build grade of the project's quality analysis.</summary>
public enum ProjectGradeSource
{
    /// <summary>The "Note déployée": the assurance seal of the release deployed in production.</summary>
    Deployed = 1,

    /// <summary>The assurance seal of the newest candidate release (built, not deployed yet).</summary>
    Candidate = 2,

    /// <summary>The "Note build": the grade of the latest finished graded run, lowered by the open findings.</summary>
    Quality = 3
}
