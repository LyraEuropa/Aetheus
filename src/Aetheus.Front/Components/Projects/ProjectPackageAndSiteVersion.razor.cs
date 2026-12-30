// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Front.Components.Projects;

public partial class ProjectPackageAndSiteVersion
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    [Parameter, EditorRequired] public ProjectNuGetPackageDto Package { get; set; } = default!;

    /// <summary>The version deployed in production; the caller renders this component only when there is one.</summary>
    [Parameter, EditorRequired] public string SiteVersion { get; set; } = default!;

    /// <summary>When it was deployed; no date is shown without it.</summary>
    [Parameter] public DateTime? SiteVersionAt { get; set; }

    /// <summary>True in the dashboard's project table.</summary>
    [Parameter] public bool Compact { get; set; }
}
