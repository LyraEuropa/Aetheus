// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Mail;

/// <summary>The "generate and store in a vault" choice of the add-account dialog and of the password change of an
/// existing account.</summary>
[ApiController]
[Route("api/servers/{serverId:int}/mail/accounts")]
[Authorize]
[ServiceFilter(typeof(ValidateServerExistsFilter))]
public class MailVaultPasswordAccountController(IMailVaultPasswordAccountService service, IResourceAuthorizationService authz) : ControllerBase
{
    /// <summary>Creates the mailbox with a generated password stored in the vault named by the request. Takes both
    /// rights the two halves need on their own: writing the server (what creating an account takes) and writing the
    /// vault (what adding or rotating a secret takes). The vault check is organization-scoped, so a vault of an
    /// organization the caller has no role in is refused like any other. A refusal of either creates nothing. The
    /// answer names the vault and the key, never the password, and is not cached.</summary>
    [HttpPost("vault-password")]
    public async Task<ActionResult<MailAccountWithVaultPasswordDto>> Create(
        int serverId, [FromBody] CreateMailAccountWithVaultPasswordRequest request, CancellationToken ct)
    {
        if (!await CanWriteServerAndVaultAsync(serverId, request.VaultId, ct))
            return Forbid();

        var created = await service.CreateAsync(serverId, request, ct);
        Response.Headers.CacheControl = "no-store";
        return Created(string.Empty, created);
    }

    /// <summary>Changes the password of an existing account to a generated one stored in the vault named by the
    /// request (the key rotated when the vault holds it, created otherwise). Same two rights as the creation: writing
    /// the server (what changing an account password takes) and writing the vault (what adding or rotating a secret
    /// takes), organization-scoped. A refusal of either queues nothing and writes nothing. The answer names the vault
    /// and the key, never the password, and is not cached.</summary>
    [HttpPost("{accountId:int}/vault-password")]
    public async Task<ActionResult<MailAccountPasswordInVaultDto>> ChangePassword(
        int serverId, int accountId, [FromBody] ChangeMailAccountPasswordWithVaultRequest request, CancellationToken ct)
    {
        if (!await CanWriteServerAndVaultAsync(serverId, request.VaultId, ct))
            return Forbid();

        var changed = await service.ChangePasswordAsync(serverId, accountId, request, ct);
        Response.Headers.CacheControl = "no-store";
        return Ok(changed);
    }

    private async Task<bool> CanWriteServerAndVaultAsync(int serverId, int vaultId, CancellationToken ct) =>
        await authz.HasPermissionAsync(User, ResourceType.Server, serverId, Permission.Write, ct)
        && await authz.HasPermissionAsync(User, ResourceType.Vault, vaultId, Permission.Write, ct);
}
