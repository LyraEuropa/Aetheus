// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Projects;

/// <summary>A project of the status API with its open analysis findings by severity. <paramref name="Analysed"/> is
/// false when the project has no analysis report at all, so the counts mean "never analysed", not "clean".</summary>
public sealed record ProjectStatusProjectRow(
    int Id,
    string Name,
    string? RepositoryUrl,
    bool Analysed,
    int Critical,
    int High,
    int Medium,
    int Low,
    int Info);

/// <summary>The release a project has deployed, with the run that deployed it (<see cref="RunId"/> and the run
/// fields are null when the release names no run or the run was purged) and the release series and number of the
/// run that built it, from which the application version is read.</summary>
public sealed record ProjectStatusDeployedRelease(
    int ProjectId,
    string Version,
    string? ReleaseCommitSha,
    int? RunId,
    int? RunNumber,
    string? PipelineName,
    PipelineStatus? Status,
    DateTime? StartedAt,
    DateTime? FinishedAt,
    string? RunCommitSha,
    string? ReleaseSeries,
    int? ReleaseNumber);

/// <summary>The open CVE of a project; <see cref="Inventoried"/> is false when the vulnerability watch has no
/// inventory of the project, so the counts mean "never watched", not "no CVE".</summary>
public sealed record ProjectStatusVulnerabilityRow(
    int ProjectId,
    bool Inventoried,
    int Total,
    int Critical,
    int High,
    int Medium,
    int Low,
    IReadOnlyList<ProjectStatusVulnerabilityDto> Top);

/// <summary>Read-only queries of the project status API. Every method reads a whole list of projects in one SQL
/// command, so the list endpoint costs the same number of commands for one project or for a hundred.</summary>
public interface IProjectStatusRepository
{
    /// <summary>The projects, by name. <paramref name="readableProjectIds"/> null means every project (a site Admin);
    /// <paramref name="projectId"/> narrows the read to one project.</summary>
    Task<List<ProjectStatusProjectRow>> GetProjectsAsync(
        IReadOnlyCollection<int>? readableProjectIds, int? projectId, CancellationToken ct = default);

    /// <summary>The newest <paramref name="runs"/> runs of each project, newest first.</summary>
    Task<Dictionary<int, List<ProjectStatusRunDto>>> GetRecentRunsAsync(
        IReadOnlyCollection<int> projectIds, int runs, CancellationToken ct = default);

    /// <summary>The release each project has deployed; a project with none has no entry.</summary>
    Task<Dictionary<int, ProjectStatusDeployedRelease>> GetDeployedReleasesAsync(
        IReadOnlyCollection<int> projectIds, CancellationToken ct = default);

    /// <summary>The open CVE of each project and its <paramref name="top"/> most severe items.</summary>
    Task<Dictionary<int, ProjectStatusVulnerabilityRow>> GetVulnerabilitiesAsync(
        IReadOnlyCollection<int> projectIds, int top, CancellationToken ct = default);
}
