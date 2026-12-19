// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Analysis;

internal sealed class AnalysisPortfolioProjectRepository(AppDbContext db)
{
    private readonly AnalysisProjectSummaryRepository _projectSummary = new(db);

    public async Task<List<AnalysisPortfolioProjectDto>> GetAsync(
        IReadOnlyCollection<int>? accessibleProjectIds,
        CancellationToken ct)
    {
        var query = db.Projects.AsNoTracking().AsQueryable();
        if (accessibleProjectIds is not null)
        {
            var projectIds = accessibleProjectIds.ToArray();
            query = query.Where(project => projectIds.Contains(project.Id));
        }

        var projects = await query
            .Select(project => new
            {
                project.Id,
                project.Name,
                project.OrganizationId,
                OrganizationName = project.Organization.Name,
                // One grouped read of the project's reports: the count and the latest completion from the same group.
                Reports = db.AnalysisReports
                    .Where(report => report.ProjectId == project.Id)
                    .GroupBy(report => report.ProjectId)
                    .Select(group => new ReportsRow(group.Count(), group.Max(report => (DateTime?)report.CompletedAt)))
                    .FirstOrDefault(),
                // One grouped read of the project's open findings, each severity a filtered count of that one group
                // (like the project summary's findings counts), instead of one correlated count per figure.
                Findings = db.AnalysisFindings
                    .Where(finding => finding.ProjectId == project.Id && finding.Status == AnalysisFindingStatus.Open)
                    .GroupBy(finding => finding.ProjectId)
                    .Select(group => new OpenFindingsRow(
                        group.Count(),
                        group.Count(finding => finding.Severity == AnalysisSeverity.Critical),
                        group.Count(finding => finding.Severity == AnalysisSeverity.High)))
                    .FirstOrDefault(),
                // Whole history on purpose (user decision): every finding ever reported new on this project.
                NewCount = db.AnalysisFindingOccurrences
                    .Where(occurrence => occurrence.AnalysisReport.ProjectId == project.Id && occurrence.IsNew)
                    .Select(occurrence => occurrence.AnalysisFindingId)
                    .Distinct()
                    .Count()
            })
            .OrderBy(project => project.Name)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var grades = await _projectSummary.GetGradesAsync(
            projects.Select(project => project.Id).ToArray(), ct).ConfigureAwait(false);
        return projects.Select(project =>
        {
            var grade = grades.GetValueOrDefault(project.Id);
            // R-66: a graded project shows the counts of its grade's findings line, like the project summary: the
            // open findings of the graded branch plus those without branch. A finding seen only on another branch
            // (an old analysis of main while develop is graded) stays open and listed, but no longer shows here
            // beside a grade it does not lower. A project without grade counts all its open findings.
            var counted = grade?.Findings?.Counts;
            return new AnalysisPortfolioProjectDto
            {
                ProjectId = project.Id,
                ProjectName = project.Name,
                OrganizationId = project.OrganizationId,
                OrganizationName = project.OrganizationName,
                ReportCount = project.Reports?.Count ?? 0,
                OpenCount = counted is null ? project.Findings?.Open ?? 0 : AnalysisFindingScore.Total(counted),
                NewCount = project.NewCount,
                CriticalCount = counted?.Critical ?? project.Findings?.Critical ?? 0,
                HighCount = counted?.High ?? project.Findings?.High ?? 0,
                LastAnalysisAt = project.Reports?.LastCompletedAt,
                Grade = grade
            };
        }).ToList();
    }

    private sealed record ReportsRow(int Count, DateTime? LastCompletedAt);

    private sealed record OpenFindingsRow(int Open, int Critical, int High);
}
