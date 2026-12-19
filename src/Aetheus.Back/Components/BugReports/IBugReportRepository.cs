// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.BugReports;

public interface IBugReportRepository
{
    /// <summary>The inbox id of a report this project already received under this sender identifier.</summary>
    Task<int?> FindIdByReportIdAsync(int projectId, Guid reportId, CancellationToken ct = default);

    /// <summary>Saves a new report. False, with nothing saved, when another report of the project already holds the
    /// same sender identifier: two sends of one report raced and the other won.</summary>
    Task<bool> TryAddAsync(BugReport report, CancellationToken ct = default);

    Task SaveChangesAsync(CancellationToken ct = default);

    /// <summary>One page of a project's inbox, without the (large) states: newest first unless the request sorts,
    /// narrowed by the grid's column filters.</summary>
    Task<(List<BugReportSummaryDto> Items, int Total)> GetPagedAsync(
        int projectId, BugReportStatus? status, int page, int pageSize,
        IReadOnlyList<GridFilter>? columnFilters, string? sortBy, bool sortDescending, CancellationToken ct = default);

    /// <summary>The report of that project, tracked; null when it belongs to another project.</summary>
    Task<BugReport?> FindForProjectAsync(int projectId, int id, CancellationToken ct = default);
}
