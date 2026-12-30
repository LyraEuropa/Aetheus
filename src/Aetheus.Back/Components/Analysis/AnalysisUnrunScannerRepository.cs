// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines.Events;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Analysis;

/// <summary>
/// Closes the findings whose scanner no longer runs. A report only closes what its own scanner no longer reports
/// (<see cref="AnalysisInsightsRepository.MarkMissingFindingsFixedAsync"/>), so a scanner whose step is no longer run
/// at all (its condition is false, the language left the repository, or the step was removed) publishes nothing and
/// its findings stayed open for ever: four High ruff findings of Astranya on Python files deleted on 2026-11-23 kept
/// the project graded D. Here a complete, successful run of the pipeline that produced a finding closes it when the
/// run published no report of that finding's scanner, did not observe the finding through another scanner, and no
/// other source (another pipeline, the vulnerability watch) still reports it in its latest report on the branch.
/// A run that failed, was cancelled or ended partial, a run with a failed, timed-out or cancelled step, and a run that
/// published no analysis report at all close nothing: they are not a complete analysis.
/// </summary>
internal sealed class AnalysisUnrunScannerRepository(AppDbContext db)
{
    /// <summary>Closes the findings the run proves are no longer observed and returns how many it closed.</summary>
    /// <param name="scope">The run's pipeline, project and branch as the completion already loaded them; null reads
    /// them here. With it, a run outside a project or without a branch (most runs) costs no query at all on the
    /// completion path.</param>
    public async Task<int> CloseFindingsOfScannersNoLongerRunAsync(
        int runId, CompletedRunScope? scope, DateTime now, CancellationToken ct)
    {
        scope ??= await db.PipelineRuns.AsNoTracking()
            .Where(item => item.Id == runId)
            .Select(item => new CompletedRunScope(item.PipelineId, item.Pipeline.ProjectId, item.BranchName))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (scope is not { ProjectId: { } projectId, BranchName: { } branchName }
            || string.IsNullOrWhiteSpace(branchName))
            return 0;
        var pipelineId = scope.PipelineId;

        // The stored status, not the requested one: the completion may have turned a requested Success into a
        // Failed (an artifact never collected) or found the run already ended. A skipped step is not a failure;
        // a row written before Skipped existed is Cancelled with its condition.
        var complete = await db.PipelineRuns.AsNoTracking()
            .AnyAsync(run => run.Id == runId
                && run.Status == PipelineStatus.Success && !run.ResultRefused
                && !db.PipelineStepRuns.Any(step => step.PipelineRunId == runId
                    && (step.Status == TaskExecutionStatus.Failed
                        || step.Status == TaskExecutionStatus.Timeout
                        || (step.Status == TaskExecutionStatus.Cancelled && step.SkippedCondition == null))), ct)
            .ConfigureAwait(false);
        if (!complete) return 0;

        // Any report, whatever its status: a scanner that failed or found nothing to analyse already decided through
        // its own report (a failed one closes nothing), and is not a scanner that no longer runs.
        var ranScanners = await db.AnalysisReports.AsNoTracking()
            .Where(report => report.PipelineRunId == runId)
            .Select(report => report.ScannerKey)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (ranScanners.Count == 0) return 0;

        var candidates = await db.AnalysisFindings
            .Where(finding => finding.ProjectId == projectId
                && finding.Status != AnalysisFindingStatus.Fixed
                && finding.Occurrences.Any(occurrence => occurrence.BranchName == branchName
                    && !ranScanners.Contains(occurrence.ScannerKey)
                    && db.PipelineRuns.Any(source => source.Id == occurrence.AnalysisReport.PipelineRunId
                        && source.PipelineId == pipelineId))
                && !finding.Occurrences.Any(occurrence => occurrence.AnalysisReport.PipelineRunId == runId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (candidates.Count == 0) return 0;

        var stillObserved = await StillObservedElsewhereAsync(
            projectId, pipelineId, branchName, [.. candidates.Select(finding => finding.Id)], ct).ConfigureAwait(false);
        var closed = 0;
        foreach (var finding in candidates.Where(finding => !stillObserved.Contains(finding.Id)))
        {
            finding.Status = AnalysisFindingStatus.Fixed;
            finding.ResolvedAt = now;
            finding.ResolvedByAnalysisReportId = null;
            finding.ResolvedByPipelineRunId = runId;
            finding.Resolution = AnalysisFindingResolution.ScannerNoLongerRun;
            finding.UpdatedAt = now;
            closed++;
        }
        if (closed > 0) await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return closed;
    }

    /// <summary>The candidates another source still reports: a source outside this pipeline (another pipeline, or a
    /// report of no run such as the vulnerability watch) whose latest report on the branch carries the finding.</summary>
    private async Task<HashSet<int>> StillObservedElsewhereAsync(
        int projectId,
        int pipelineId,
        string branchName,
        List<int> candidateIds,
        CancellationToken ct)
    {
        var outside = await db.AnalysisFindingOccurrences.AsNoTracking()
            .Where(occurrence => candidateIds.Contains(occurrence.AnalysisFindingId)
                && occurrence.BranchName == branchName
                && !db.PipelineRuns.Any(source => source.Id == occurrence.AnalysisReport.PipelineRunId
                    && source.PipelineId == pipelineId))
            .Select(occurrence => new
            {
                occurrence.AnalysisReport.PipelineRunId,
                occurrence.ScannerKey,
                occurrence.AnalysisReport.ReportPath
            })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (outside.Count == 0) return [];

        var runIds = outside.Where(source => source.PipelineRunId.HasValue).Select(source => source.PipelineRunId!.Value).Distinct().ToList();
        var pipelineOfRun = await db.PipelineRuns.AsNoTracking()
            .Where(run => runIds.Contains(run.Id))
            .Select(run => new { run.Id, run.PipelineId })
            .ToDictionaryAsync(run => run.Id, run => run.PipelineId, ct)
            .ConfigureAwait(false);
        var sources = outside
            .Select(source => (
                PipelineId: source.PipelineRunId is { } id && pipelineOfRun.TryGetValue(id, out var owner) ? owner : (int?)null,
                source.ScannerKey,
                ReportPath: AnalysisMetricIdentity.WithSlashes(source.ReportPath)))
            .Distinct()
            .ToList();

        var latestReportIds = new List<int>();
        foreach (var (sourcePipelineId, scannerKey, reportPath) in sources)
        {
            // A file is one source whichever separators its path was written with.
            var reports = db.AnalysisReports.AsNoTracking()
                .Where(report => report.ProjectId == projectId
                    && report.BranchName == branchName
                    && report.ScannerKey == scannerKey
                    && (report.ReportPath == null ? null : report.ReportPath.Replace("\\", "/")) == reportPath);
            reports = sourcePipelineId is { } owner
                ? reports.Where(report => db.PipelineRuns.Any(run => run.Id == report.PipelineRunId && run.PipelineId == owner))
                : reports.Where(report => report.PipelineRunId == null);
            var latest = await reports
                .OrderByDescending(report => report.CompletedAt)
                .ThenByDescending(report => report.Id)
                .Select(report => (int?)report.Id)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (latest is { } latestId) latestReportIds.Add(latestId);
        }
        if (latestReportIds.Count == 0) return [];

        return (await db.AnalysisFindingOccurrences.AsNoTracking()
            .Where(occurrence => latestReportIds.Contains(occurrence.AnalysisReportId)
                && candidateIds.Contains(occurrence.AnalysisFindingId))
            .Select(occurrence => occurrence.AnalysisFindingId)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false)).ToHashSet();
    }
}
