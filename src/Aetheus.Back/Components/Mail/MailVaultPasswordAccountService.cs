// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Mail.Mailbox;
using Aetheus.Back.Components.Vaults;

namespace Aetheus.Back.Components.Mail;

/// <summary>
/// A mailbox an application logs in with (for example the SMTP sender of a product): Aetheus generates its password
/// with <see cref="MailPasswordGenerator"/> (a CSPRNG), queues the account creation (or the password change of an
/// existing account) with it and stores it in the vault the caller chose, so the application's pipelines read it from
/// there. The value goes from memory to the account task (encrypted at rest like any mail task) and to the vault's own
/// save path (encrypted, versioned, audited by key only); it is never logged and never answered.
/// <para>
/// Creation, order and failure path: the vault and the key are checked first, so a vault that does not exist (404) or
/// a key it already holds (409, never overwritten: the vault's secret API has no overwrite option) refuses the request
/// before any account is created. The secret is stored only once <see cref="IMailService.CreateAccountAsync"/> has
/// accepted the task: a refused creation (unknown domain, existing address, server not manageable) leaves the vault
/// untouched. The one remaining window is a vault write that fails after the task was queued (the key added
/// meanwhile, which the unique (vault, key) index refuses, or the database failing between the two writes): the error
/// reaches the caller and the mailbox then has a password nobody holds; changing the account's password recovers it.
/// Nothing is rolled back silently and no success is reported in that case.
/// </para>
/// <para>
/// Password change, order and failure path: the vault is read first (404 refuses before anything is queued) and the
/// key looked up in it. The change task is queued through <see cref="IMailService.UpdateAccountAsync"/>, the same path
/// as a typed password (an account of another server, an invalid password or a server that cannot be managed refuses
/// there, and the vault is left untouched). Only then is the vault written: a key it holds is rotated through
/// <see cref="IVaultService.RotateSecretAsync"/>, the vault's own rotation path, which records a "Rotated" version (who
/// and when; the history stores no value) and deletes no secret and no version; a key it does not hold is created. A key removed between the read and the rotation
/// is created instead. The remaining window is the same as for a creation: a vault write that fails after the change
/// was queued (the database failing, the key added meanwhile) reaches the caller as an error, the mailbox then has a
/// password nobody holds and the vault still holds the previous value; generating again recovers it. No success is
/// reported in that case.
/// </para>
/// </summary>
public sealed class MailVaultPasswordAccountService(IMailService mailService, IVaultService vaults) : IMailVaultPasswordAccountService
{
    /// <summary>Error code the front matches to name the key conflict.</summary>
    public const string KeyExistsCode = "VaultSecretKeyExists";

    public async Task<MailAccountWithVaultPasswordDto> CreateAsync(
        int serverId, CreateMailAccountWithVaultPasswordRequest request, CancellationToken ct = default)
    {
        var key = RequiredKey(request.VaultKey);
        var vault = await ReadVaultAsync(request.VaultId, ct).ConfigureAwait(false);
        if (FindSecret(vault, key) is not null)
            throw new ConflictException($"The vault already holds a secret named '{key}'.", KeyExistsCode);

        var password = MailPasswordGenerator.NewPassword();
        var account = await mailService.CreateAccountAsync(serverId, new CreateMailAccountRequest
        {
            Email = request.Email,
            Password = password,
            QuotaMb = request.QuotaMb
        }, ct).ConfigureAwait(false);

        await vaults.CreateSecretAsync(request.VaultId, new CreateVaultSecretRequest { Key = key, Value = password }, ct)
            .ConfigureAwait(false);

        return new MailAccountWithVaultPasswordDto
        {
            Account = account,
            VaultId = request.VaultId,
            VaultName = vault.Name,
            VaultKey = key
        };
    }

    public async Task<MailAccountPasswordInVaultDto> ChangePasswordAsync(
        int serverId, int accountId, ChangeMailAccountPasswordWithVaultRequest request, CancellationToken ct = default)
    {
        var key = RequiredKey(request.VaultKey);
        var vault = await ReadVaultAsync(request.VaultId, ct).ConfigureAwait(false);
        var existing = FindSecret(vault, key);

        var password = MailPasswordGenerator.NewPassword();
        var account = await mailService.UpdateAccountAsync(serverId, accountId,
            new UpdateMailAccountRequest { NewPassword = password }, ct).ConfigureAwait(false);

        var rotated = existing is not null
            && await vaults.RotateSecretAsync(request.VaultId, existing.Id,
                new RotateVaultSecretRequest { Value = password, ExpiresAt = existing.ExpiresAt }, ct).ConfigureAwait(false) is not null;
        if (!rotated)
        {
            await vaults.CreateSecretAsync(request.VaultId, new CreateVaultSecretRequest { Key = key, Value = password }, ct)
                .ConfigureAwait(false);
        }

        return new MailAccountPasswordInVaultDto
        {
            Account = account,
            VaultId = request.VaultId,
            VaultName = vault.Name,
            VaultKey = key,
            RotatedExisting = rotated
        };
    }

    private static string RequiredKey(string requested)
    {
        var key = requested.Trim();
        if (key.Length == 0)
            throw new BadRequestException("The secret key is required.");
        return key;
    }

    private async Task<VaultDetailDto> ReadVaultAsync(int vaultId, CancellationToken ct) =>
        await vaults.GetVaultDetailAsync(vaultId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException("Vault not found");

    private static VaultSecretDto? FindSecret(VaultDetailDto vault, string key) =>
        vault.Secrets.FirstOrDefault(secret => string.Equals(secret.Key, key, StringComparison.Ordinal));
}
