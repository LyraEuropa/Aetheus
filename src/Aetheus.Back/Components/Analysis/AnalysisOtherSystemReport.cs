// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Analysis;

/// <summary>
/// One run can publish the same file from a Linux and from a Windows agent. Neither report corrects the other: a finding
/// one of them carries is not fixed by the better figure of the other, the worst of the two decides. A later report of
/// the same system does replace the earlier one (a retried step), so only the other system's latest report counts.
/// </summary>
internal static class AnalysisOtherSystemReport
{
    /// <summary>The latest report of the run in which the other system's agent published the same path, or null.</summary>
    public static async Task<int?> LatestIdAsync(
        AppDbContext db,
        int? runId,
        int reportId,
        string scannerKey,
        string? publishedPath,
        Func<AnalysisReport, string?> pathOf,
        CancellationToken ct)
    {
        var path = AnalysisMetricIdentity.WithSlashes(publishedPath);
        // Without a separator the path names no system, so there is no other one to tell apart.
        if (runId is null || path?.Contains('/') != true) return null;
        var reports = await db.AnalysisReports.AsNoTracking()
            .Where(report => report.PipelineRunId == runId && report.ScannerKey == scannerKey && report.Id != reportId)
            .OrderByDescending(report => report.Id)
            .Select(report => new AnalysisReport { Id = report.Id, StepName = report.StepName, ReportPath = report.ReportPath })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var windows = AnalysisMetricIdentity.IsWindowsForm(publishedPath);
        return reports
            .Find(report => AnalysisMetricIdentity.WithSlashes(pathOf(report)) == path
                && AnalysisMetricIdentity.IsWindowsForm(pathOf(report)) != windows)
            ?.Id;
    }
}
