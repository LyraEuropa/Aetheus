// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Auth;

namespace Aetheus.Back.Components.BugReports;

/// <summary>The ingestion keys of a project's bug inbox: Admin on the project to list, generate and revoke them.
/// The plaintext key is in the answer to the creation and nowhere else.</summary>
[ApiController]
[Route("api/projects/{projectId:int}/bug-report-keys")]
[Authorize]
public sealed class BugReportKeysController(
    IBugReportKeyService keys,
    IResourceAuthorizationService authz) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<List<BugReportKeyDto>>> List(int projectId, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, ResourceType.Project, projectId, Permission.Admin, ct))
            return Forbid();
        return Ok(await keys.ListAsync(projectId, ct));
    }

    [HttpPost]
    public async Task<ActionResult<CreatedBugReportKeyDto>> Create(
        int projectId, [FromBody] CreateBugReportKeyRequest request, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, ResourceType.Project, projectId, Permission.Admin, ct))
            return Forbid();
        // A token never mints a credential: only an interactive session does (like personal access tokens).
        if (PatPrincipalCheck.IsPatPrincipal(User))
            return StatusCode(StatusCodes.Status403Forbidden,
                new ApiError { Message = "Personal access tokens cannot manage ingestion keys; use an interactive session." });

        var created = await keys.CreateAsync(projectId, request, User.Identity?.Name ?? "unknown", ct);
        return created is null ? NotFound() : StatusCode(StatusCodes.Status201Created, created);
    }

    [HttpPost("{keyId:int}/revoke")]
    public async Task<IActionResult> Revoke(int projectId, int keyId, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, ResourceType.Project, projectId, Permission.Admin, ct))
            return Forbid();
        if (PatPrincipalCheck.IsPatPrincipal(User))
            return StatusCode(StatusCodes.Status403Forbidden,
                new ApiError { Message = "Personal access tokens cannot manage ingestion keys; use an interactive session." });

        return await keys.RevokeAsync(projectId, keyId, ct) ? NoContent() : NotFound();
    }
}
