// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.BugReports;

internal sealed class BugReportService(
    IBugReportRepository repo,
    IBugReportScreenshotStore screenshots,
    TimeProvider timeProvider,
    IAuditService audit,
    ILogger<BugReportService> logger) : IBugReportService
{
    public async Task<BugReportIngestOutcome> IngestAsync(int projectId, BugReportUpload upload, CancellationToken ct = default)
    {
        var existing = await repo.FindIdByReportIdAsync(projectId, upload.Report.ReportId, ct).ConfigureAwait(false);
        if (existing is not null)
            return new BugReportIngestOutcome(existing.Value, Created: false);

        string? screenshotPath = null;
        if (upload.Screenshot is not null)
            screenshotPath = await screenshots.SaveAsync(projectId, upload.Screenshot, ct).ConfigureAwait(false);

        var report = ToEntity(projectId, upload, screenshotPath);
        bool created;
        try
        {
            created = await repo.TryAddAsync(report, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Nothing references the file: it must not stay behind.
            DeleteScreenshot(screenshotPath);
            throw;
        }

        if (!created)
        {
            // Two sends of the same report raced: the other one won, this one answers with its id.
            DeleteScreenshot(screenshotPath);
            var winner = await repo.FindIdByReportIdAsync(projectId, upload.Report.ReportId, ct).ConfigureAwait(false);
            return winner is null
                ? throw new InvalidOperationException("A bug report was refused as a duplicate, but none is stored.")
                : new BugReportIngestOutcome(winner.Value, Created: false);
        }

        // Identifiers and sizes only: the content of a report is never logged.
        logger.LogInformation("Bug report {Id} received for project {ProjectId} (screenshot: {HasScreenshot})",
            report.Id, projectId, screenshotPath is not null);
        return new BugReportIngestOutcome(report.Id, Created: true);
    }

    public async Task<PaginatedResult<BugReportSummaryDto>> GetPageAsync(
        int projectId, BugReportStatus? status, PaginationRequest request, CancellationToken ct = default)
    {
        var (page, pageSize) = request.Normalize();
        var (items, total) = await repo.GetPagedAsync(
            projectId, status, page, pageSize, request.Filters, request.SortBy, request.SortDescending, ct).ConfigureAwait(false);
        return new PaginatedResult<BugReportSummaryDto> { Items = items, TotalCount = total, Page = page, PageSize = pageSize };
    }

    public async Task<BugReportDetailDto?> GetAsync(int projectId, int id, CancellationToken ct = default)
    {
        var report = await repo.FindForProjectAsync(projectId, id, ct).ConfigureAwait(false);
        return report is null ? null : ToDetail(report);
    }

    public async Task<Stream?> OpenScreenshotAsync(int projectId, int id, CancellationToken ct = default)
    {
        var report = await repo.FindForProjectAsync(projectId, id, ct).ConfigureAwait(false);
        return report?.ScreenshotPath is null ? null : screenshots.Open(report.ScreenshotPath);
    }

    public async Task<BugReportDetailDto?> SetStatusAsync(
        int projectId, int id, BugReportStatus status, string by, CancellationToken ct = default)
    {
        var report = await repo.FindForProjectAsync(projectId, id, ct).ConfigureAwait(false);
        if (report is null)
            return null;
        if (report.Status != status)
        {
            report.Status = status;
            report.ClosedAt = status == BugReportStatus.Closed ? timeProvider.GetUtcNow().UtcDateTime : null;
            report.ClosedBy = status == BugReportStatus.Closed ? by : null;
            await repo.SaveChangesAsync(ct).ConfigureAwait(false);
            await audit.LogAsync(status == BugReportStatus.Closed ? "Closed" : "Reopened", "BugReport", id, $"project={projectId}", ct)
                .ConfigureAwait(false);
        }
        return ToDetail(report);
    }

    private void DeleteScreenshot(string? path)
    {
        if (path is not null)
            screenshots.Delete(path);
    }

    private static BugReport ToEntity(int projectId, BugReportUpload upload, string? screenshotPath) => new()
    {
        ProjectId = projectId,
        ReportId = upload.Report.ReportId,
        ReportedAt = upload.ReportedAtUtc,
        AppName = upload.Report.AppName.Trim(),
        AppVersion = upload.Report.AppVersion.Trim(),
        Environment = upload.Report.Environment ?? string.Empty,
        UserId = upload.Report.User.Id ?? string.Empty,
        UserName = upload.Report.User.Name ?? string.Empty,
        UserRolesJson = upload.RolesJson,
        PageUrl = upload.Report.Page.Url ?? string.Empty,
        PageTitle = upload.Report.Page.Title ?? string.Empty,
        Description = upload.Report.Description,
        VoiceTranscript = upload.Report.VoiceTranscript,
        JsStateJson = upload.JsStateJson,
        DotnetStateJson = upload.DotnetStateJson,
        ScreenshotPath = screenshotPath
    };

    private static BugReportDetailDto ToDetail(BugReport report) => new()
    {
        Id = report.Id,
        ProjectId = report.ProjectId,
        ReportId = report.ReportId,
        ReceivedAt = report.CreatedAt,
        ReportedAt = report.ReportedAt,
        AppName = report.AppName,
        AppVersion = report.AppVersion,
        Environment = report.Environment,
        UserId = report.UserId,
        UserName = report.UserName,
        UserRoles = JsonSerializer.Deserialize<List<string>>(report.UserRolesJson) ?? [],
        PageUrl = report.PageUrl,
        PageTitle = report.PageTitle,
        Description = report.Description,
        VoiceTranscript = report.VoiceTranscript,
        JsStateJson = report.JsStateJson,
        DotnetStateJson = report.DotnetStateJson,
        Status = report.Status,
        ClosedAt = report.ClosedAt,
        ClosedBy = report.ClosedBy,
        HasScreenshot = report.ScreenshotPath is not null
    };
}
