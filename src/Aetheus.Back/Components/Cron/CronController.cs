// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Cron;

[ApiController]
[Route("api/servers/{serverId:int}/cron")]
[Authorize]
[ServiceFilter(typeof(ValidateServerExistsFilter))]
public class CronController(ICronService cronService, IResourceAuthorizationService authz) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> SaveJob(int serverId, [FromBody] CronJobSaveRequest request, CancellationToken ct)
    {
        // A1206-1: the job is a free shell command that cron runs later, so it takes what a free command takes (F-15).
        if (!await authz.HasPermissionAsync(User, ResourceType.Server, serverId, Permission.Admin, ct))
            return Forbid();
        await cronService.SaveJobAsync(serverId, request, ct);
        return Ok();
    }

    [HttpDelete]
    public async Task<IActionResult> DeleteJob(int serverId, [FromBody] CronJobDeleteRequest request, CancellationToken ct)
    {
        // A deletion carries no command: it stays a Server Write action, like stopping a service.
        if (!await authz.HasPermissionAsync(User, ResourceType.Server, serverId, Permission.Write, ct))
            return Forbid();
        await cronService.DeleteJobAsync(serverId, request, ct);
        return Ok();
    }
}
