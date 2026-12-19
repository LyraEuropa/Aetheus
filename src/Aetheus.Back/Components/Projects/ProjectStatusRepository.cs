// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Projects;

/// <summary>The read side of the project status API: four set-based reads, each one SQL command over the whole
/// project list (correlated subqueries and per-project <c>Take</c> are evaluated by PostgreSQL, never in a loop).
/// Read-only: no tracking, nothing written.</summary>
public sealed class ProjectStatusRepository(AppDbContext db) : IProjectStatusRepository
{
    /// <summary>The launch variable a run started by another run carries (the same reading as the run lineage).</summary>
    private const string UpstreamRunVariable = "UPSTREAM_RUN_ID";

    public async Task<List<ProjectStatusProjectRow>> GetProjectsAsync(
        IReadOnlyCollection<int>? readableProjectIds, int? projectId, CancellationToken ct = default)
    {
        var projects = db.Projects.AsNoTracking();
        if (readableProjectIds is not null)
        {
            var readable = readableProjectIds.ToArray();
            projects = projects.Where(project => readable.Contains(project.Id));
        }

        if (projectId is { } onlyId)
            projects = projects.Where(project => project.Id == onlyId);

        return await projects
            .OrderBy(project => project.Name)
            .ThenBy(project => project.Id)
            .Select(project => new ProjectStatusProjectRow(
                project.Id,
                project.Name,
                project.RepositoryUrl,
                db.AnalysisReports.Any(report => report.ProjectId == project.Id),
                db.AnalysisFindings.Count(finding => finding.ProjectId == project.Id
                    && finding.Status == AnalysisFindingStatus.Open && finding.Severity == AnalysisSeverity.Critical),
                db.AnalysisFindings.Count(finding => finding.ProjectId == project.Id
                    && finding.Status == AnalysisFindingStatus.Open && finding.Severity == AnalysisSeverity.High),
                db.AnalysisFindings.Count(finding => finding.ProjectId == project.Id
                    && finding.Status == AnalysisFindingStatus.Open && finding.Severity == AnalysisSeverity.Medium),
                db.AnalysisFindings.Count(finding => finding.ProjectId == project.Id
                    && finding.Status == AnalysisFindingStatus.Open && finding.Severity == AnalysisSeverity.Low),
                db.AnalysisFindings.Count(finding => finding.ProjectId == project.Id
                    && finding.Status == AnalysisFindingStatus.Open
                    && (finding.Severity == AnalysisSeverity.Info || finding.Severity == AnalysisSeverity.None))))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<Dictionary<int, List<ProjectStatusRunDto>>> GetRecentRunsAsync(
        IReadOnlyCollection<int> projectIds, int runs, CancellationToken ct = default)
    {
        if (projectIds.Count == 0) return [];
        var ids = projectIds.ToArray();
        var rows = await db.Projects.AsNoTracking()
            .Where(project => ids.Contains(project.Id))
            .Select(project => new
            {
                project.Id,
                Runs = db.PipelineRuns
                    .Where(run => run.Pipeline.ProjectId == project.Id)
                    .OrderByDescending(run => run.StartedAt)
                    .ThenByDescending(run => run.Id)
                    .Take(runs)
                    .Select(run => new ProjectStatusRunDto
                    {
                        RunId = run.Id,
                        RunNumber = run.BuildNumber,
                        PipelineName = run.Pipeline.Name,
                        Status = run.Status,
                        // Started by another run: a trigger step names it, or its launch variables name its parent.
                        Trigger = db.PipelineStepRuns.Any(step => step.TriggeredRunId == run.Id)
                            || run.AdditionalVariablesJson.Contains(UpstreamRunVariable)
                                ? (PipelineTriggerType?)PipelineTriggerType.Downstream
                                : null,
                        StartedAt = run.StartedAt,
                        FinishedAt = run.CompletedAt,
                        CommitSha = run.CommitHash
                    })
                    .ToList()
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return rows.ToDictionary(row => row.Id, row => row.Runs);
    }

    public async Task<Dictionary<int, ProjectStatusDeployedRelease>> GetDeployedReleasesAsync(
        IReadOnlyCollection<int> projectIds, CancellationToken ct = default)
    {
        if (projectIds.Count == 0) return [];
        var ids = projectIds.ToArray();
        // The newest release carrying the Deployed status, in the order the analysis grade reads it. A deploy step
        // rewrites the live release's PipelineRunId to the run that deployed it; the run that built it stays in
        // CreatedByPipelineRunId.
        var rows = await db.Releases.AsNoTracking()
            .Where(release => ids.Contains(release.ProjectId) && release.Status == ReleaseStatus.Deployed)
            .GroupBy(release => release.ProjectId)
            .Select(group => group
                .OrderByDescending(release => release.PublishedAt != null)
                .ThenByDescending(release => release.PublishedAt)
                .ThenByDescending(release => release.Id)
                .Select(release => new ProjectStatusDeployedRelease(
                    release.ProjectId,
                    release.Version,
                    release.CommitHash,
                    release.PipelineRun == null ? null : (int?)release.PipelineRun.Id,
                    release.PipelineRun == null ? null : (int?)release.PipelineRun.BuildNumber,
                    release.PipelineRun == null ? null : release.PipelineRun.Pipeline.Name,
                    release.PipelineRun == null ? null : (PipelineStatus?)release.PipelineRun.Status,
                    release.PipelineRun == null ? null : (DateTime?)release.PipelineRun.StartedAt,
                    release.PipelineRun == null ? null : release.PipelineRun.CompletedAt,
                    release.PipelineRun == null ? null : release.PipelineRun.CommitHash,
                    release.CreatedByPipelineRun != null
                        ? release.CreatedByPipelineRun.ReleaseSeries
                        : release.PipelineRun == null ? null : release.PipelineRun.ReleaseSeries,
                    release.CreatedByPipelineRun != null
                        ? release.CreatedByPipelineRun.ReleaseNumber
                        : release.PipelineRun == null ? null : release.PipelineRun.ReleaseNumber))
                .First())
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return rows.ToDictionary(row => row.ProjectId);
    }

    public async Task<Dictionary<int, ProjectStatusVulnerabilityRow>> GetVulnerabilitiesAsync(
        IReadOnlyCollection<int> projectIds, int top, CancellationToken ct = default)
    {
        if (projectIds.Count == 0) return [];
        var ids = projectIds.ToArray();
        // An open CVE is an open match of the project's own organization, counted once per advisory, as the CVE watch
        // page of the project counts it.
        var rows = await db.Projects.AsNoTracking()
            .Where(project => ids.Contains(project.Id))
            .Select(project => new ProjectStatusVulnerabilityRow(
                project.Id,
                db.ProjectInventories.Any(inventory => inventory.ProjectId == project.Id
                    && inventory.OrganizationId == project.OrganizationId),
                db.VulnerabilityMatches
                    .Where(match => match.ProjectId == project.Id && match.OrganizationId == project.OrganizationId
                        && match.ClosedAt == null)
                    .Select(match => match.Advisory.ExternalId).Distinct().Count(),
                db.VulnerabilityMatches
                    .Where(match => match.ProjectId == project.Id && match.OrganizationId == project.OrganizationId
                        && match.ClosedAt == null && match.Advisory.Severity == AnalysisSeverity.Critical)
                    .Select(match => match.Advisory.ExternalId).Distinct().Count(),
                db.VulnerabilityMatches
                    .Where(match => match.ProjectId == project.Id && match.OrganizationId == project.OrganizationId
                        && match.ClosedAt == null && match.Advisory.Severity == AnalysisSeverity.High)
                    .Select(match => match.Advisory.ExternalId).Distinct().Count(),
                db.VulnerabilityMatches
                    .Where(match => match.ProjectId == project.Id && match.OrganizationId == project.OrganizationId
                        && match.ClosedAt == null && match.Advisory.Severity == AnalysisSeverity.Medium)
                    .Select(match => match.Advisory.ExternalId).Distinct().Count(),
                db.VulnerabilityMatches
                    .Where(match => match.ProjectId == project.Id && match.OrganizationId == project.OrganizationId
                        && match.ClosedAt == null && match.Advisory.Severity == AnalysisSeverity.Low)
                    .Select(match => match.Advisory.ExternalId).Distinct().Count(),
                db.VulnerabilityMatches
                    .Where(match => match.ProjectId == project.Id && match.OrganizationId == project.OrganizationId
                        && match.ClosedAt == null)
                    .Select(match => new ProjectStatusVulnerabilityDto
                    {
                        Id = match.Advisory.ExternalId,
                        CveId = match.Advisory.PrimaryCveId,
                        Ecosystem = match.Ecosystem,
                        Package = match.PackageName,
                        Severity = match.Advisory.Severity,
                        FixedVersion = match.FixedVersion
                    })
                    .Distinct()
                    .OrderByDescending(item => item.Severity)
                    .ThenBy(item => item.Id)
                    .ThenBy(item => item.Package)
                    .Take(top)
                    .ToList()))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return rows.ToDictionary(row => row.ProjectId);
    }
}
