// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Servers;

/// <summary>
/// R15-8: "Mettre à jour le serveur", the system updates of a Linux server ordered from its page. It needs the named
/// permission <see cref="PermissionKeys.ServerSystemUpgrade"/> on the server, the one <c>POST api/servers/{id}/system/upgrade</c>
/// checks (an Organization Admin's by default, R-11): Server Write alone is refused (BACK-003, the strictest rule wins
/// for one effect). The refusals that follow (Windows, no grant, busy server, packages being installed) are the service's.
/// <para>A separate endpoint on purpose: <c>system/upgrade</c> queues <see cref="OperationKind.SystemPackageUpgrade"/> (the
/// ADR-024 apt-get upgrade, dry-run or apply, behind the patch-manage grant and its critical-package abort), while this one
/// queues the O-36 unit (<see cref="OperationKind.SystemUpdateBeforeReboot"/>, behind the <c>host.system-update</c> grant,
/// with its apt lock, report and server hold). Two effects, two grants, one permission.</para>
/// </summary>
[ApiController]
[Route("api/servers/{serverId:int}/system-update")]
[Authorize]
[ServiceFilter(typeof(ValidateServerExistsFilter))]
public sealed class ServerSystemUpdateController(IServerSystemUpdateRequestService service, IResourceAuthorizationService authz)
    : ControllerBase
{
    [HttpPost]
    public async Task<ActionResult<ServerSystemUpdateOrderedDto>> Order(int serverId, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, PermissionKeys.ServerSystemUpgrade, serverId, ct))
            return Forbid();
        return Ok(await service.OrderAsync(serverId, User.Identity?.Name ?? "unknown", ct));
    }
}
