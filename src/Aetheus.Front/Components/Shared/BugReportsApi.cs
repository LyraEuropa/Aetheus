// SPDX-License-Identifier: EUPL-1.2
using System.Net.Http;
using System.Net.Http.Json;
using Aetheus.Shared.Components.Shared;
using Microsoft.AspNetCore.WebUtilities;

namespace Aetheus.Front.Components.Shared;

/// <summary>A project's bug inbox and the ingestion keys its applications send reports with (Admin on the project).</summary>
public sealed class BugReportsApi(HttpClient http) : ApiClientBase(http)
{
    public async Task<PaginatedResult<BugReportSummaryDto>> GetPageAsync(
        int projectId, int page, int pageSize, IReadOnlyList<GridFilter>? filters = null,
        string? sortBy = null, bool sortDescending = false, CancellationToken ct = default)
    {
        var query = BuildPaginationQuery(page, pageSize, null, sortBy, sortDescending);
        // The grid's column header filters, in the indexed form the API binds.
        var url = GridColumnFilters.AddTo(
            QueryHelpers.AddQueryString($"api/projects/{projectId}/bug-reports", query), filters);
        return await Http.GetFromJsonAsync<PaginatedResult<BugReportSummaryDto>>(url, JsonOptions.Web, ct)
            .ConfigureAwait(false) ?? new();
    }

    public Task<BugReportDetailDto?> GetAsync(int projectId, int id, CancellationToken ct = default) =>
        GetJsonAsync<BugReportDetailDto>($"api/projects/{projectId}/bug-reports/{id}", ct);

    /// <summary>The PNG of a report, or null when it has none.</summary>
    public async Task<byte[]?> GetScreenshotAsync(int projectId, int id, CancellationToken ct = default)
    {
        var response = await Http.GetAsync($"api/projects/{projectId}/bug-reports/{id}/screenshot", ct).ConfigureAwait(false);
        return response.IsSuccessStatusCode
            ? await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false)
            : null;
    }

    public Task<BugReportDetailDto?> SetStatusAsync(int projectId, int id, BugReportStatus status, CancellationToken ct = default) =>
        PutJsonAsync<UpdateBugReportStatusRequest, BugReportDetailDto>(
            $"api/projects/{projectId}/bug-reports/{id}/status", new UpdateBugReportStatusRequest { Status = status }, ct);

    public async Task<List<BugReportKeyDto>> GetKeysAsync(int projectId, CancellationToken ct = default) =>
        await GetJsonAsync<List<BugReportKeyDto>>($"api/projects/{projectId}/bug-report-keys", ct).ConfigureAwait(false) ?? [];

    public Task<CreatedBugReportKeyDto?> CreateKeyAsync(int projectId, CreateBugReportKeyRequest request, CancellationToken ct = default) =>
        PostJsonAsync<CreateBugReportKeyRequest, CreatedBugReportKeyDto>($"api/projects/{projectId}/bug-report-keys", request, ct);

    public Task<ApiStatus> RevokeKeyAsync(int projectId, int keyId, CancellationToken ct = default) =>
        PostNoBodyAsync($"api/projects/{projectId}/bug-report-keys/{keyId}/revoke", ct);
}
