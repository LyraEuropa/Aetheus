// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Front.Components.Projects.ProjectDetailSections;

/// <summary>The version a project's overview shows: the NuGet one for a library (with the deployed site's beside it when it has
/// one), else what is deployed, else the release published and never deployed, else unknown with what the project lacks.</summary>
public partial class ProjectOverviewVersionItem
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    [Parameter, EditorRequired] public ProjectDetailDto Project { get; set; } = default!;

    private string UnknownHint => L[Project.Pipelines.Count == 0 ? "ProjectVersionNoPipelineHint" : "ProjectVersionNoReleaseHint"];
}
