// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.BugReports;

/// <summary>A project's bug inbox. Reserved to the administrators of the project (Admin on it, which a platform
/// administrator holds on every project): reports carry user names, page addresses and application state.</summary>
[ApiController]
[Route("api/projects/{projectId:int}/bug-reports")]
[Authorize]
public sealed class BugReportsController(
    IBugReportService reports,
    IResourceAuthorizationService authz) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<PaginatedResult<BugReportSummaryDto>>> List(
        int projectId, [FromQuery] PaginationRequest request, [FromQuery] BugReportStatus? status, CancellationToken ct)
    {
        if (!await CanAdminAsync(projectId, ct))
            return Forbid();
        return Ok(await reports.GetPageAsync(projectId, status, request, ct));
    }

    [HttpGet("{id:int}")]
    public async Task<ActionResult<BugReportDetailDto>> Get(int projectId, int id, CancellationToken ct)
    {
        if (!await CanAdminAsync(projectId, ct))
            return Forbid();
        var report = await reports.GetAsync(projectId, id, ct);
        return report is null ? NotFound() : Ok(report);
    }

    [HttpGet("{id:int}/screenshot")]
    public async Task<IActionResult> Screenshot(int projectId, int id, CancellationToken ct)
    {
        if (!await CanAdminAsync(projectId, ct))
            return Forbid();
        var stream = await reports.OpenScreenshotAsync(projectId, id, ct);
        if (stream is null)
            return NotFound();
        // A report is private to the project's administrators: no cache, shared or not, keeps it.
        Response.Headers.CacheControl = "private, no-store";
        return File(stream, "image/png");
    }

    [HttpPut("{id:int}/status")]
    public async Task<ActionResult<BugReportDetailDto>> SetStatus(
        int projectId, int id, [FromBody] UpdateBugReportStatusRequest request, CancellationToken ct)
    {
        if (!await CanAdminAsync(projectId, ct))
            return Forbid();
        var report = await reports.SetStatusAsync(projectId, id, request.Status, User.Identity?.Name ?? "unknown", ct);
        return report is null ? NotFound() : Ok(report);
    }

    private Task<bool> CanAdminAsync(int projectId, CancellationToken ct) =>
        authz.HasPermissionAsync(User, ResourceType.Project, projectId, Permission.Admin, ct);
}
