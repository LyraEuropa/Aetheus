// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.BugReports;

/// <summary>The answer to an ingestion: the inbox id, and whether this call created the report.</summary>
public sealed record BugReportIngestOutcome(int Id, bool Created);

public interface IBugReportService
{
    /// <summary>Stores a report in the project of the key that sent it, or answers the id it already has under the
    /// same sender identifier (a retry).</summary>
    Task<BugReportIngestOutcome> IngestAsync(int projectId, BugReportUpload upload, CancellationToken ct = default);

    Task<PaginatedResult<BugReportSummaryDto>> GetPageAsync(
        int projectId, BugReportStatus? status, PaginationRequest request, CancellationToken ct = default);

    Task<BugReportDetailDto?> GetAsync(int projectId, int id, CancellationToken ct = default);

    /// <summary>The PNG of a report of that project, or null when the report or its screenshot does not exist.</summary>
    Task<Stream?> OpenScreenshotAsync(int projectId, int id, CancellationToken ct = default);

    /// <summary>Opens or closes a report; null when it is not one of the project's.</summary>
    Task<BugReportDetailDto?> SetStatusAsync(int projectId, int id, BugReportStatus status, string by, CancellationToken ct = default);
}
