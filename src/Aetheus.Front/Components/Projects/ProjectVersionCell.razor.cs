// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Projects;

/// <summary>The version cell of the project list: the deployed version and its date, else the latest candidate version
/// (tagged "candidate") and its date, else "version unknown". Nothing is invented: the values come from the project row.</summary>
public partial class ProjectVersionCell
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    [Parameter, EditorRequired] public ProjectDto Project { get; set; } = default!;

    /// <summary>True on a tile, where nothing else names the value ("Version 1.8.0"); false under the list's own "Version"
    /// header, where the bare number reads cleaner.</summary>
    [Parameter] public bool Labeled { get; set; }

    /// <summary>True in a fixed-width list cell: the value, its tag and its date each take their own line.</summary>
    [Parameter] public bool Stacked { get; set; }

    /// <summary>True in the dashboard's project table: the version text alone (deployed, else latest candidate), no tag, no date,
    /// no tooltip (the value wraps when the cell is narrow, it is never cut), and nothing when no version is known.</summary>
    [Parameter] public bool Compact { get; set; }

    private bool HasDeployed => !string.IsNullOrWhiteSpace(Project.DeployedVersion);

    private bool HasCandidate => !string.IsNullOrWhiteSpace(Project.CandidateVersion);

    /// <summary>What the project lacks to have a version: a pipeline, or a published release.</summary>
    private string UnknownHint => L[Project.PipelineCount == 0 ? "ProjectVersionNoPipelineHint" : "ProjectVersionNoReleaseHint"];

    private string CssClass => (Stacked ? "project-version project-version-stacked" : Compact ? "project-version project-version-compact" : "project-version")
        + (Project.NuGetPackage is not null && HasDeployed ? " project-version-paired" : string.Empty);

    private string ValueText(string? version) =>
        Labeled ? ProjectDeployedVersionText.For(L, version) : ShortId.Shorten(version!.Trim());

    /// <summary>The tooltip of the version: the full value when the text shows it shortened; none in the compact cell.</summary>
    private string? ValueTitle(string? version) =>
        Compact ? null : ProjectDeployedVersionText.FullValue(version);

    private static string? DateText(DateTime? at) => at?.ToString("d", System.Globalization.CultureInfo.CurrentCulture);

    private string? DateHint(string key, DateTime? at) =>
        at is { } value ? string.Format(L[key], value.ToString("F", System.Globalization.CultureInfo.CurrentCulture)) : null;
}
