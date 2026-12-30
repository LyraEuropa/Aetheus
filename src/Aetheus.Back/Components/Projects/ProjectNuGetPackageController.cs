// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Projects;

[ApiController]
[Route("api/Projects/{id:int}/nuget-package")]
[Authorize]
public class ProjectNuGetPackageController(IProjectNuGetPackageService service, IResourceAuthorizationService authz) : ControllerBase
{
    /// <summary>VER-27: says which package the library project publishes on nuget.org (none to clear it). Same permission as
    /// editing the project.</summary>
    [HttpPut]
    public async Task<IActionResult> Set(int id, [FromBody] SetProjectNuGetPackageRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await authz.HasPermissionAsync(User, ResourceType.Project, id, Permission.Write, ct))
            return Forbid();

        return await service.SetPackageAsync(id, request.PackageId, ct) ? NoContent() : NotFound();
    }
}
