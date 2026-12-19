// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Mail;

/// <summary>Creates a mailbox, or changes the password of an existing one, with a password Aetheus generates and keeps
/// in a vault the caller chose.</summary>
public interface IMailVaultPasswordAccountService
{
    /// <summary>Generates the password, queues the account creation with it, then stores it in the vault under the key
    /// asked (a key the vault already holds is refused with 409 before anything is created). The caller's right to write the server and the vault is
    /// checked by the controller before this runs. The answer never carries the password.</summary>
    Task<MailAccountWithVaultPasswordDto> CreateAsync(
        int serverId, CreateMailAccountWithVaultPasswordRequest request, CancellationToken ct = default);

    /// <summary>Generates a new password for the account, queues its password change through the same path as a typed
    /// password, then writes the vault under the key asked: a key the vault holds is rotated (a "Rotated" version is
    /// recorded, nothing is deleted), an absent key is created. The caller's right to write the server and the vault is checked by the
    /// controller before this runs. The answer never carries the password.</summary>
    Task<MailAccountPasswordInVaultDto> ChangePasswordAsync(
        int serverId, int accountId, ChangeMailAccountPasswordWithVaultRequest request, CancellationToken ct = default);
}
