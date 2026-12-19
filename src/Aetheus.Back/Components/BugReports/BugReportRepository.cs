// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;
using Npgsql;

namespace Aetheus.Back.Components.BugReports;

internal sealed class BugReportRepository(AppDbContext db) : IBugReportRepository
{
    private const int SummaryDescriptionLength = 200;

    public async Task<int?> FindIdByReportIdAsync(int projectId, Guid reportId, CancellationToken ct = default)
    {
        var id = await db.BugReports.AsNoTracking()
            .Where(report => report.ProjectId == projectId && report.ReportId == reportId)
            .Select(report => report.Id)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return id == 0 ? null : id;
    }

    public async Task<bool> TryAddAsync(BugReport report, CancellationToken ct = default)
    {
        db.BugReports.Add(report);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.Entry(report).State = EntityState.Detached;
            return false;
        }
    }

    public Task SaveChangesAsync(CancellationToken ct = default) => db.SaveChangesAsync(ct);

    public async Task<(List<BugReportSummaryDto> Items, int Total)> GetPagedAsync(
        int projectId, BugReportStatus? status, int page, int pageSize,
        IReadOnlyList<GridFilter>? columnFilters, string? sortBy, bool sortDescending, CancellationToken ct = default)
    {
        var query = db.BugReports.AsNoTracking().Where(report => report.ProjectId == projectId);
        if (status is not null)
            query = query.Where(report => report.Status == status);

        // The grid's header filters narrow the page and its count; an unknown column is a 400, never ignored.
        query = BugReportListQuery.Columns.ApplyFilters(query, columnFilters);
        var total = await query.CountAsync(ct).ConfigureAwait(false);
        var ordered = string.IsNullOrWhiteSpace(sortBy)
            ? query.OrderByDescending(report => report.CreatedAt)
            : BugReportListQuery.Columns.ApplySorts(query, [new GridSort { Field = sortBy, Descending = sortDescending }])!;
        var items = await ordered
            .ThenByDescending(report => report.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(report => new BugReportSummaryDto
            {
                Id = report.Id,
                ReportId = report.ReportId,
                ReceivedAt = report.CreatedAt,
                AppName = report.AppName,
                AppVersion = report.AppVersion,
                Environment = report.Environment,
                UserName = report.UserName,
                PageUrl = report.PageUrl,
                PageTitle = report.PageTitle,
                Description = report.Description.Length > SummaryDescriptionLength
                    ? report.Description.Substring(0, SummaryDescriptionLength)
                    : report.Description,
                Status = report.Status,
                HasScreenshot = report.ScreenshotPath != null
            })
            .ToListAsync(ct).ConfigureAwait(false);
        return (items, total);
    }

    public Task<BugReport?> FindForProjectAsync(int projectId, int id, CancellationToken ct = default) =>
        db.BugReports.FirstOrDefaultAsync(report => report.ProjectId == projectId && report.Id == id, ct);
}
