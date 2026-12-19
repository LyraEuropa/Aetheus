// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Mail;

/// <summary>Recette R-33: tests, from the UI and without SSH, whether Dovecot accepts the value a vault holds as the
/// password of a mailbox.</summary>
public interface IMailVaultPasswordTestService
{
    /// <summary>Reads the vault value server-side and queues the <see cref="OperationKind.MailAuthTest"/> task with it in
    /// the encrypted task environment; answers the task id only. 404 for an unknown account, vault or key, 400 for a
    /// value that is not a valid mailbox password, a server whose mail cannot be managed or a helper older than
    /// version 7. The caller's rights are checked by the controller before this runs.</summary>
    Task<MailTaskQueuedDto> TestAsync(
        int serverId, int accountId, TestMailAccountVaultPasswordRequest request, CancellationToken ct = default);
}
