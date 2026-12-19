// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Mail;

/// <summary>Recette R-33: "Tester le mot de passe du coffre" on a mailbox, next to the vault-password routes of
/// <see cref="MailVaultPasswordAccountController"/>.</summary>
[ApiController]
[Route("api/servers/{serverId:int}/mail/accounts")]
[Authorize]
[ServiceFilter(typeof(ValidateServerExistsFilter))]
public class MailVaultPasswordTestController(IMailVaultPasswordTestService service, IResourceAuthorizationService authz) : ControllerBase
{
    /// <summary>Queues the test of the value the vault holds under the key asked as the password of the account. Same
    /// two rights as the password change into a vault: writing the server and writing the vault, organization-scoped.
    /// A refusal of either reads and queues nothing. The answer is the task id only (its output says accepted or
    /// refused), never the value, and is not cached.</summary>
    [HttpPost("{accountId:int}/vault-password/test")]
    public async Task<ActionResult<MailTaskQueuedDto>> Test(
        int serverId, int accountId, [FromBody] TestMailAccountVaultPasswordRequest request, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, ResourceType.Server, serverId, Permission.Write, ct)
            || !await authz.HasPermissionAsync(User, ResourceType.Vault, request.VaultId, Permission.Write, ct))
            return Forbid();

        var queued = await service.TestAsync(serverId, accountId, request, ct);
        Response.Headers.CacheControl = "no-store";
        return Ok(queued);
    }
}
