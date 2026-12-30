// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Analysis.Quality;

/// <summary>PLAN-004: the quality settings, level by level. The platform and the organizations belong to the site
/// administrator; a project is read with its read right and changed with its admin right.</summary>
[ApiController]
[Route("api/analysis/quality-settings")]
[Authorize]
public sealed class QualitySettingsController(IQualitySettingsService service, IResourceAuthorizationService authz) : ControllerBase
{
    /// <summary>A document is a few kilobytes; the file import has the same bound.</summary>
    private const int MaximumBody = 1_048_576;

    [HttpGet("platform")]
    [NotOrganizationScoped("The platform's own settings, inherited by every organization.")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<QualitySettingsDto>> GetPlatform(CancellationToken ct) =>
        Ok(await service.GetAsync(QualitySettingsTarget.Platform, ct));

    [HttpPut("platform")]
    [NotOrganizationScoped("The platform's own settings, inherited by every organization.")]
    [Authorize(Roles = "Admin")]
    [RequestSizeLimit(MaximumBody)]
    public async Task<ActionResult<QualitySettingsDto>> SavePlatform([FromBody] SaveQualitySettingsRequest request, CancellationToken ct) =>
        Ok(await service.SaveAsync(QualitySettingsTarget.Platform, request, Actor(), ct));

    [HttpGet("platform/revisions")]
    [NotOrganizationScoped("The history of the platform's own settings, inherited by every organization.")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<PaginatedResult<QualitySettingsRevisionDto>>> GetPlatformRevisions(
        [FromQuery] PaginationRequest request, CancellationToken ct) =>
        Ok(await RevisionsAsync(QualitySettingsTarget.Platform, request, ct));

    [HttpGet("organizations/{organizationId:int}")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<QualitySettingsDto>> GetOrganization(int organizationId, CancellationToken ct) =>
        Ok(await service.GetAsync(QualitySettingsTarget.Organization(organizationId), ct));

    [HttpPut("organizations/{organizationId:int}")]
    [Authorize(Roles = "Admin")]
    [RequestSizeLimit(MaximumBody)]
    public async Task<ActionResult<QualitySettingsDto>> SaveOrganization(
        int organizationId, [FromBody] SaveQualitySettingsRequest request, CancellationToken ct) =>
        Ok(await service.SaveAsync(QualitySettingsTarget.Organization(organizationId), request, Actor(), ct));

    [HttpGet("organizations/{organizationId:int}/revisions")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<PaginatedResult<QualitySettingsRevisionDto>>> GetOrganizationRevisions(
        int organizationId, [FromQuery] PaginationRequest request, CancellationToken ct) =>
        Ok(await RevisionsAsync(QualitySettingsTarget.Organization(organizationId), request, ct));

    [HttpGet("projects/{projectId:int}")]
    public async Task<ActionResult<QualitySettingsDto>> GetProject(int projectId, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, ResourceType.Project, projectId, Permission.Read, ct)) return Forbid();
        return Ok(await service.GetAsync(QualitySettingsTarget.Project(projectId), ct));
    }

    [HttpPut("projects/{projectId:int}")]
    [RequestSizeLimit(MaximumBody)]
    public async Task<ActionResult<QualitySettingsDto>> SaveProject(
        int projectId, [FromBody] SaveQualitySettingsRequest request, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, ResourceType.Project, projectId, Permission.Admin, ct)) return Forbid();
        return Ok(await service.SaveAsync(QualitySettingsTarget.Project(projectId), request, Actor(), ct));
    }

    [HttpGet("projects/{projectId:int}/revisions")]
    public async Task<ActionResult<PaginatedResult<QualitySettingsRevisionDto>>> GetProjectRevisions(
        int projectId, [FromQuery] PaginationRequest request, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, ResourceType.Project, projectId, Permission.Read, ct)) return Forbid();
        return Ok(await RevisionsAsync(QualitySettingsTarget.Project(projectId), request, ct));
    }

    private Task<PaginatedResult<QualitySettingsRevisionDto>> RevisionsAsync(
        QualitySettingsTarget target, PaginationRequest request, CancellationToken ct)
    {
        var (page, pageSize) = request.Normalize();
        return service.GetRevisionsAsync(target, page, pageSize, ct);
    }

    private string Actor() => User.Identity?.Name ?? "unknown";
}
