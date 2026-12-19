// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Components.Vaults;

namespace Aetheus.Back.Components.Mail;

/// <summary>
/// Recette R-33: an application logs in to its mailbox with the password its deployment reads from a vault, and nobody
/// could tell without SSH whether that value is the one Dovecot accepts. This service reads the value through the
/// vault's own decryption path (<see cref="IVaultService.RevealSecretValueAsync"/>, which audits the read by key) and
/// queues <c>mail-manage auth-test</c> with it: the value travels only in the task environment, encrypted at rest like
/// every password-bearing mail task, and reaches the helper over stdin. It is never logged, never answered and never
/// put in an exception message; the audit names the address and the key only. The answer is the task id; its output
/// carries one <c>AUTH accepted|refused</c> line (<see cref="MailTaskOutputParser.ParseAuthTest"/>).
/// <para>
/// Order: the account (404) and the server's mail management (400) are checked first, then the helper version (400),
/// then the vault and its key (404), so a request refused for any of those reasons decrypts nothing. A value that is
/// not a valid mailbox password (400) is refused before anything is queued.
/// </para>
/// </summary>
public sealed class MailVaultPasswordTestService(
    IMailRepository repo,
    IServerRepository serverRepo,
    ITaskService taskService,
    IVaultService vaults,
    IEncryptionService encryption,
    IAuditService audit) : IMailVaultPasswordTestService
{
    /// <summary>The first mail-manage helper version that has the <c>auth-test</c> sub-command.</summary>
    internal const int MinimumHelperVersion = 7;

    public async Task<MailTaskQueuedDto> TestAsync(
        int serverId, int accountId, TestMailAccountVaultPasswordRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var key = request.VaultKey.Trim();
        if (key.Length == 0)
            throw new BadRequestException("The secret key is required.");

        var account = await repo.GetAccountAsync(accountId, ct).ConfigureAwait(false);
        if (account is null || account.MailDomain.ServerId != serverId)
            throw new NotFoundException($"Mail account {accountId} not found on this server.");
        await EnsureManageableAsync(serverId, ct).ConfigureAwait(false);

        var password = await ReadVaultValueAsync(request.VaultId, key, ct).ConfigureAwait(false);
        if (!MailValidation.IsValidPassword(password))
            throw new BadRequestException(
                $"The value of '{key}' is not a valid mailbox password ({PasswordPolicy.MinimumLength} to " +
                $"{PasswordPolicy.MaximumLength} characters, no control characters).");

        var env = new Dictionary<string, string>(StringComparer.Ordinal) { [MailSetupEnv.AccountPassword] = password };
        var task = ServerTaskFactory.Operation(serverId, MailTaskNames.VaultPasswordTestPrefix + account.Email,
            OperationKind.MailAuthTest, account.Email, timeoutSeconds: 30);
        task.EnvironmentVariables = TaskEnvProtection.Protect(encryption, JsonSerializer.Serialize(env));
        await TaskQueuePersistence.PersistAndNotifyAsync(repo.AddTaskAsync, taskService, task, ct).ConfigureAwait(false);
        await audit.LogAsync("MailVaultPasswordTest", "Mail", serverId, $"{account.Email} ({key})", ct).ConfigureAwait(false);
        return new MailTaskQueuedDto { TaskId = task.Id };
    }

    private async Task EnsureManageableAsync(int serverId, CancellationToken ct)
    {
        var server = await serverRepo.FindServerAsync(serverId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Server {serverId} not found.");
        if (!server.MailSetupAvailable)
            throw new BadRequestException(
                "Mail management is not enabled on this server. Re-run the agent installer with the mail-setup " +
                "capability (--enable-mail-setup) to grant the controlled-sudo helper.");
        var state = await repo.GetStateAsync(serverId, ct).ConfigureAwait(false);
        if (state is null || state.HelperVersion < MinimumHelperVersion)
            throw new BadRequestException(
                $"The mail helper of this server cannot test a password (version {state?.HelperVersion ?? 0}, " +
                $"{MinimumHelperVersion} required). Update the agent on this server (re-run the agent installer with --enable-mail-setup), then retry.");
    }

    private async Task<string> ReadVaultValueAsync(int vaultId, string key, CancellationToken ct)
    {
        var vault = await vaults.GetVaultDetailAsync(vaultId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException("Vault not found");
        var secret = vault.Secrets.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.Ordinal))
            ?? throw new NotFoundException($"The vault holds no secret named '{key}'.");
        return await vaults.RevealSecretValueAsync(vaultId, secret.Id, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"The vault holds no secret named '{key}'.");
    }
}
