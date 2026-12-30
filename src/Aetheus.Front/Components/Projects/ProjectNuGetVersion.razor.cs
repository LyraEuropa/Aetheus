// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Front.Components.Projects;

public partial class ProjectNuGetVersion
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    [Parameter, EditorRequired] public ProjectNuGetPackageDto Package { get; set; } = default!;

    /// <summary>True when nothing else names the value ("Version 1.1.0").</summary>
    [Parameter] public bool Labeled { get; set; }

    /// <summary>True in the dashboard's project table.</summary>
    [Parameter] public bool Compact { get; set; }

    /// <summary>Where the version comes from, or why there is none.</summary>
    private string Hint => ProjectNuGetPackageText.Describe(L, Package);
}
