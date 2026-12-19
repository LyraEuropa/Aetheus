// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Dashboards;

public partial class DashboardProjectsGrid
{
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    /// <summary>Null while the dashboard is loading.</summary>
    [Parameter] public IReadOnlyList<ProjectDto>? Projects { get; set; }
    [Parameter] public bool IsLoading { get; set; }

    /// <summary>The enlarged page: the table fills the page height and shows more rows per page.</summary>
    [Parameter] public bool Large { get; set; }

    private AetheusDataGrid<ProjectDto>? _grid;
    private IReadOnlyList<ProjectDto>? _sourceProjects;
    private IReadOnlyList<ProjectDto>? _rows;

    /// <summary>The projects alphabetical by name (culture-aware, case-insensitive), whatever order the list came in; two of the same name keep a stable order (by id).</summary>
    internal static IReadOnlyList<ProjectDto> InNameOrder(IEnumerable<ProjectDto> projects) =>
        [.. projects.OrderBy(project => project.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(project => project.Id)];

    protected override void OnParametersSet()
    {
        if (ReferenceEquals(Projects, _sourceProjects))
            return;
        _sourceProjects = Projects;
        _rows = Projects is null ? null : InNameOrder(Projects);
    }

    /// <summary>The name of the grade a row shows (its tooltip): deployed, candidate or build grade.</summary>
    private string? GradeSourceLabel(ProjectGradeSource? source) => source switch
    {
        ProjectGradeSource.Deployed => L["ProjectDeployedGrade"].Value,
        ProjectGradeSource.Candidate => L["ProjectCandidateGrade"].Value,
        ProjectGradeSource.Quality => L["ProjectBuildGrade"].Value,
        _ => null
    };

    /// <summary>Notes the rows held before new ones land, so a project that appeared reads bold for a few seconds.</summary>
    public Task Refresh() => _grid?.Refresh() ?? Task.CompletedTask;
}
