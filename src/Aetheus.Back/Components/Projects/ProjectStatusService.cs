// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Analysis;

namespace Aetheus.Back.Components.Projects;

/// <summary>Composes the project status from the set-based reads of <see cref="IProjectStatusRepository"/> and the
/// analysis grade port (<see cref="IProjectAnalysisGradeReader"/>, the source of the portfolio and the project list),
/// so the list costs a fixed number of SQL commands whatever the number of projects. Writes nothing.</summary>
public sealed class ProjectStatusService(
    IProjectStatusRepository repository,
    IProjectAnalysisGradeReader grades,
    TimeProvider timeProvider) : IProjectStatusService
{
    internal const int DefaultRuns = 10;
    internal const int MaxRuns = 50;
    internal const int TopVulnerabilities = 5;

    /// <summary>The <c>?runs=</c> query value, defaulted to 10 and clamped to 1..50.</summary>
    internal static int ClampRuns(int? runs) => Math.Clamp(runs ?? DefaultRuns, 1, MaxRuns);

    public Task<IReadOnlyList<ProjectStatusSnapshotDto>> GetStatusesAsync(
        IReadOnlyCollection<int>? readableProjectIds, int? runs, CancellationToken ct = default) =>
        ComposeAsync(readableProjectIds, null, runs, ct);

    public async Task<ProjectStatusSnapshotDto?> GetStatusAsync(int projectId, int? runs, CancellationToken ct = default) =>
        (await ComposeAsync(null, projectId, runs, ct).ConfigureAwait(false)).SingleOrDefault();

    private async Task<IReadOnlyList<ProjectStatusSnapshotDto>> ComposeAsync(
        IReadOnlyCollection<int>? readableProjectIds, int? projectId, int? runs, CancellationToken ct)
    {
        var projects = await repository.GetProjectsAsync(readableProjectIds, projectId, ct).ConfigureAwait(false);
        if (projects.Count == 0) return [];

        var ids = projects.ConvertAll(project => project.Id);
        // One DbContext: the reads run one after the other, each over the whole list.
        var recentRuns = await repository.GetRecentRunsAsync(ids, ClampRuns(runs), ct).ConfigureAwait(false);
        var deployed = await repository.GetDeployedReleasesAsync(ids, ct).ConfigureAwait(false);
        var vulnerabilities = await repository.GetVulnerabilitiesAsync(ids, TopVulnerabilities, ct).ConfigureAwait(false);
        var gradesByProject = await grades.GetGradesAsync(ids, ct).ConfigureAwait(false);
        var generatedAt = timeProvider.GetUtcNow().UtcDateTime;

        return projects.ConvertAll(project => new ProjectStatusSnapshotDto
        {
            Id = project.Id,
            Name = project.Name,
            RepositoryUrl = PublicRepositoryUrl(project.RepositoryUrl),
            LastDeployment = deployed.TryGetValue(project.Id, out var release) ? Deployment(release) : null,
            RecentRuns = recentRuns.GetValueOrDefault(project.Id) ?? [],
            Findings = Findings(project, gradesByProject.GetValueOrDefault(project.Id)),
            Vulnerabilities = vulnerabilities.TryGetValue(project.Id, out var cve) ? Vulnerabilities(cve) : null,
            GeneratedAt = generatedAt
        });
    }

    /// <summary>The repository address without user information, query or fragment (a token could hide there); null
    /// when there is none or it is not an absolute http(s) address.</summary>
    internal static string? PublicRepositoryUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return null;
        return uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
    }

    internal static ProjectStatusDeploymentDto Deployment(ProjectStatusDeployedRelease release) => new()
    {
        PipelineName = release.PipelineName,
        RunId = release.RunId,
        RunNumber = release.RunNumber,
        Status = release.Status,
        StartedAt = release.StartedAt,
        FinishedAt = release.FinishedAt,
        // The release names the commit it was built from; a deploy run may have checked out another repository head.
        CommitSha = NullIfBlank(release.ReleaseCommitSha) ?? NullIfBlank(release.RunCommitSha),
        Version = ProjectDeployedVersion.Read(release.ReleaseSeries, release.ReleaseNumber, release.Version)
    };

    /// <summary>Null when the project was never analysed: zero counts would then read as a clean project. R-66: a graded
    /// project reports the counts of its grade's findings line (the open findings of the graded branch, plus those
    /// without branch), so the counts match the grade; a project without grade reports all its open findings.</summary>
    internal static ProjectStatusFindingsDto? Findings(ProjectStatusProjectRow project, AnalysisGradeSummaryDto? grade)
    {
        if (!project.Analysed && grade is null) return null;
        var counted = grade?.Findings?.Counts;
        return new ProjectStatusFindingsDto
        {
            Critical = counted?.Critical ?? project.Critical,
            High = counted?.High ?? project.High,
            Medium = counted?.Medium ?? project.Medium,
            Low = counted?.Low ?? project.Low,
            Info = counted?.Info ?? project.Info,
            Grade = grade is null ? null : new ProjectStatusGradeDto
            {
                OverallGrade = grade.OverallGrade,
                MinimumGrade = grade.MinimumGrade,
                DeployedGrade = grade.Qualification?.Grade,
                Completeness = grade.Completeness,
                LimitingDomain = grade.LimitingDomain,
                FindingsGrade = grade.Findings?.Grade,
                Reasons = grade.Reasons ?? [],
                EvaluatedAt = grade.EvaluatedAt,
                Domains = [.. grade.Domains.Select(domain => new ProjectStatusDomainGradeDto
                {
                    Domain = domain.Domain,
                    Grade = domain.Grade,
                    Required = domain.Required,
                    Completeness = domain.Completeness,
                    EvaluatedAt = domain.EvaluatedAt
                })]
            }
        };
    }

    /// <summary>Null when the watch has no inventory of the project and no open CVE: it never watched it.</summary>
    internal static ProjectStatusVulnerabilitiesDto? Vulnerabilities(ProjectStatusVulnerabilityRow row) =>
        !row.Inventoried && row.Total == 0
            ? null
            : new ProjectStatusVulnerabilitiesDto
            {
                Total = row.Total,
                Critical = row.Critical,
                High = row.High,
                Medium = row.Medium,
                Low = row.Low,
                Top = row.Top
            };

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
