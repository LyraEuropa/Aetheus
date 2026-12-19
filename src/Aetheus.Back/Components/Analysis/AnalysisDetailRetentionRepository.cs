// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Analysis;

/// <summary>
/// The selection of expired analysis detail runs project by project in short, bounded statements: what a
/// project keeps (the newest report of each scanner, the reports of its retained releases) is read once per
/// selection, then the expired reports are walked oldest first in keyset pages of
/// <see cref="CandidatePageSize"/> filtered by plain predicates, and only the reports of a page are probed for
/// detail rows. The former single query evaluated a "newest of its scanner" probe and the release
/// subqueries for every old report of the projects and exceeded the 30 s command timeout in production,
/// every hour (the detail retention) and on every over-budget sweep (the storage budget).
/// </summary>
public sealed class AnalysisDetailRetentionRepository(AppDbContext db) : IAnalysisDetailRetentionRepository
{
    /// <summary>Expired reports read per selection statement.</summary>
    internal const int CandidatePageSize = 500;

    /// <summary>
    /// Per project and cutoff, the last report of the oldest-first prefix already found without detail.
    /// A report whose detail is gone never gets it back, so a later selection of the same sweep (this
    /// repository lives for one scope) resumes after it instead of reading the purged backlog again. A
    /// report the selection returned is never part of that prefix: a caller that purged it only in part
    /// gets it again.
    /// </summary>
    private readonly Dictionary<(int ProjectId, DateTime Cutoff), ReportKey> _withoutDetailUpTo = [];

    public async Task<IReadOnlyList<ProjectAnalysisRetention>> GetProjectRetentionsAsync(CancellationToken ct = default)
    {
        var rows = await db.Projects.AsNoTracking()
            .Select(project => new
            {
                project.Id,
                project.DataRetentionProfile,
                project.AnalysisDetailRetentionDays
            })
            .ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Select(row => new ProjectAnalysisRetention(
            row.Id,
            DataRetentionProfiles.Resolve(row.DataRetentionProfile, new DataRetentionOverrides
            {
                AnalysisDetailRetentionDays = row.AnalysisDetailRetentionDays
            }).AnalysisDetailRetentionDays))];
    }

    public async Task<List<int>> GetReportsWithExpiredDetailAsync(
        DateTime cutoff, IReadOnlyCollection<int> projectIds, int limit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(projectIds);
        var ids = new List<int>();
        foreach (var projectId in projectIds.Distinct().Order())
        {
            if (ids.Count >= limit) break;
            var expired = await ExpiredOfProjectAsync(projectId, cutoff, limit - ids.Count, ct).ConfigureAwait(false);
            ids.AddRange(expired.Select(report => report.Id));
        }
        return ids;
    }

    public async Task<DateTime?> GetOldestPurgeableReportDateAsync(int projectId, DateTime nowUtc, CancellationToken ct = default)
    {
        var expired = await ExpiredOfProjectAsync(projectId, nowUtc, 1, ct).ConfigureAwait(false);
        return expired.Count == 0 ? null : expired[0].CreatedAt;
    }

    /// <summary>Up to <paramref name="limit"/> reports of the project created before <paramref name="cutoff"/>
    /// that still hold detail and are not kept, oldest first.</summary>
    private async Task<List<ReportKey>> ExpiredOfProjectAsync(int projectId, DateTime cutoff, int limit, CancellationToken ct)
    {
        var found = new List<ReportKey>();
        if (limit <= 0) return found;
        var kept = await KeptReportsAsync(projectId, ct).ConfigureAwait(false);
        ReportKey? after = _withoutDetailUpTo.TryGetValue((projectId, cutoff), out var resume) ? resume : null;
        while (found.Count < limit)
        {
            var page = await CandidatePageAsync(projectId, cutoff, kept, after, ct).ConfigureAwait(false);
            if (page.Count == 0) break;
            var holding = await HoldingDetailAsync([.. page.Select(report => report.Id)], ct).ConfigureAwait(false);
            foreach (var report in page)
            {
                if (holding.Contains(report.Id))
                {
                    found.Add(report);
                    if (found.Count == limit) break;
                }
                else if (found.Count == 0)
                {
                    _withoutDetailUpTo[(projectId, cutoff)] = report;
                }
            }
            if (page.Count < CandidatePageSize) break;
            after = page[^1];
        }
        return found;
    }

    /// <summary>
    /// What the project keeps whatever its age, read once per selection: the newest report of each scanner (the
    /// current state of a project analysed less often than the retention stays readable; on a same-instant tie
    /// the higher id is the newer) and the keys of its retained releases (those that still have an artifact):
    /// the run that created or recorded the release, the runs of its artifacts, its commit (which survives the
    /// deletion of old runs) and its artifacts, which a report may have analysed directly.
    /// </summary>
    private async Task<KeptReports> KeptReportsAsync(int projectId, CancellationToken ct)
    {
        // One group per scanner of the project, each answered by a backward probe of the
        // (ProjectId, ScannerKey, CreatedAt, Id) index.
        var newest = await db.AnalysisReports.AsNoTracking()
            .Where(report => report.ProjectId == projectId)
            .GroupBy(report => report.ScannerKey)
            .Select(scanner => scanner
                .OrderByDescending(report => report.CreatedAt)
                .ThenByDescending(report => report.Id)
                .Select(report => report.Id)
                .First())
            .ToListAsync(ct).ConfigureAwait(false);
        var releases = await db.Releases.AsNoTracking()
            .Where(release => release.ProjectId == projectId && release.Artifacts.Any())
            .Select(release => new
            {
                release.CreatedByPipelineRunId,
                release.PipelineRunId,
                release.CommitHash,
                Artifacts = release.Artifacts.Select(artifact => new { artifact.Id, artifact.PipelineRunId }).ToList()
            })
            .ToListAsync(ct).ConfigureAwait(false);
        var runIds = releases
            .SelectMany(release => release.Artifacts.Select(artifact => (int?)artifact.PipelineRunId)
                .Append(release.CreatedByPipelineRunId)
                .Append(release.PipelineRunId))
            .OfType<int>()
            .Distinct()
            .ToList();
        var commits = releases.Select(release => release.CommitHash).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var artifactIds = releases.SelectMany(release => release.Artifacts.Select(artifact => artifact.Id)).Distinct().ToList();
        return new KeptReports(newest, runIds, commits, artifactIds);
    }

    /// <summary>The next <see cref="CandidatePageSize"/> reports of the project created before the cutoff and
    /// not kept, oldest first, after <paramref name="after"/>: a range of the (ProjectId, CreatedAt) index
    /// filtered by plain predicates, no correlated subquery.</summary>
    private async Task<List<ReportKey>> CandidatePageAsync(
        int projectId, DateTime cutoff, KeptReports kept, ReportKey? after, CancellationToken ct)
    {
        var newest = kept.NewestIds;
        var runIds = kept.RunIds;
        var commits = kept.Commits;
        var artifactIds = kept.ArtifactIds;
        var query = db.AnalysisReports.AsNoTracking()
            .Where(report => report.ProjectId == projectId && report.CreatedAt < cutoff);
        if (after is { } last)
        {
            var at = last.CreatedAt;
            var id = last.Id;
            // ">= at" bounds the index range; the OR only orders the reports of that very instant.
            query = query.Where(report => report.CreatedAt >= at && (report.CreatedAt > at || report.Id > id));
        }
        var rows = await query
            .Where(report => !newest.Contains(report.Id)
                && (report.PipelineRunId == null || !runIds.Contains(report.PipelineRunId.Value))
                && (report.CommitHash == null || !commits.Contains(report.CommitHash))
                && (report.PipelineArtifactId == null || !artifactIds.Contains(report.PipelineArtifactId.Value)))
            .OrderBy(report => report.CreatedAt)
            .ThenBy(report => report.Id)
            .Take(CandidatePageSize)
            .Select(report => new { report.Id, report.CreatedAt })
            .ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Select(row => new ReportKey(row.Id, row.CreatedAt))];
    }

    /// <summary>The reports of one page that still hold detail: per report, one probe of the partial detail
    /// index of <c>AnalysisMetrics</c> and one of the <c>AnalysisComponents</c> report index. A report
    /// already purged costs nothing more.</summary>
    private async Task<HashSet<int>> HoldingDetailAsync(List<int> reportIds, CancellationToken ct) =>
        [.. await db.AnalysisReports.AsNoTracking()
            .Where(report => reportIds.Contains(report.Id)
                && (report.Metrics.Any(metric => metric.FilePath != null || metric.Symbol != null)
                    || report.Components.Any()))
            .Select(report => report.Id)
            .ToListAsync(ct).ConfigureAwait(false)];

    public async Task<int> DeleteMetricDetailBatchAsync(
        IReadOnlyCollection<int> reportIds, int batchSize, CancellationToken ct = default)
    {
        if (reportIds.Count == 0) return 0;
        var ids = await db.AnalysisMetrics.AsNoTracking()
            .Where(metric => reportIds.Contains(metric.AnalysisReportId)
                && (metric.FilePath != null || metric.Symbol != null))
            .Select(metric => metric.Id)
            .OrderBy(id => id)
            .Take(batchSize)
            .ToListAsync(ct).ConfigureAwait(false);
        if (ids.Count == 0) return 0;
        if (db.Database.IsRelational())
            return await db.AnalysisMetrics.Where(metric => ids.Contains(metric.Id))
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);

        var rows = await db.AnalysisMetrics.Where(metric => ids.Contains(metric.Id)).ToListAsync(ct).ConfigureAwait(false);
        db.AnalysisMetrics.RemoveRange(rows);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return rows.Count;
    }

    public async Task<int> DeleteComponentBatchAsync(
        IReadOnlyCollection<int> reportIds, int batchSize, CancellationToken ct = default)
    {
        if (reportIds.Count == 0) return 0;
        var ids = await db.AnalysisComponents.AsNoTracking()
            .Where(component => reportIds.Contains(component.AnalysisReportId))
            .Select(component => component.Id)
            .OrderBy(id => id)
            .Take(batchSize)
            .ToListAsync(ct).ConfigureAwait(false);
        if (ids.Count == 0) return 0;
        if (db.Database.IsRelational())
            return await db.AnalysisComponents.Where(component => ids.Contains(component.Id))
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);

        var rows = await db.AnalysisComponents.Where(component => ids.Contains(component.Id)).ToListAsync(ct).ConfigureAwait(false);
        db.AnalysisComponents.RemoveRange(rows);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return rows.Count;
    }

    /// <summary>A report's position in the oldest-first walk.</summary>
    private readonly record struct ReportKey(int Id, DateTime CreatedAt);

    private sealed record KeptReports(List<int> NewestIds, List<int> RunIds, List<string> Commits, List<int> ArtifactIds);
}
