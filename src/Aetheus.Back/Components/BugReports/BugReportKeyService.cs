// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.BugReports;

internal sealed class BugReportKeyService(
    IBugReportKeyRepository repo,
    TokenHashKeys tokenHashKeys,
    TimeProvider timeProvider,
    IAuditService audit) : IBugReportKeyService
{
    public async Task<CreatedBugReportKeyDto?> CreateAsync(
        int projectId, CreateBugReportKeyRequest request, string createdBy, CancellationToken ct = default)
    {
        if (!await repo.ProjectExistsAsync(projectId, ct).ConfigureAwait(false))
            return null;

        var plaintext = BugReportConstants.KeyPrefix + AuthTokenHelper.GenerateSecureToken();
        var key = new BugReportKey
        {
            ProjectId = projectId,
            Name = request.Name.Trim(),
            KeyHash = tokenHashKeys.Hash(TokenHashPurpose.BugReportKey, plaintext),
            KeyPrefix = plaintext[..BugReportConstants.PrefixDisplayLength],
            CreatedBy = createdBy
        };
        repo.Add(key);
        await repo.SaveChangesAsync(ct).ConfigureAwait(false);
        await audit.LogAsync("Created", "BugReportKey", key.Id, $"project={projectId}; name={key.Name}", ct).ConfigureAwait(false);

        // CreatedAt is stamped by the context on insert, so the mapping runs after the save.
        return new CreatedBugReportKeyDto { Key = Map(key), PlaintextKey = plaintext };
    }

    public async Task<List<BugReportKeyDto>> ListAsync(int projectId, CancellationToken ct = default) =>
        [.. (await repo.GetForProjectAsync(projectId, ct).ConfigureAwait(false)).Select(Map)];

    public async Task<bool> RevokeAsync(int projectId, int keyId, CancellationToken ct = default)
    {
        var key = await repo.FindForProjectAsync(projectId, keyId, ct).ConfigureAwait(false);
        if (key is null || key.IsRevoked)
            return false;

        key.RevokedAt = timeProvider.GetUtcNow().UtcDateTime;
        await repo.SaveChangesAsync(ct).ConfigureAwait(false);
        await audit.LogAsync("Revoked", "BugReportKey", key.Id, $"project={projectId}", ct).ConfigureAwait(false);
        return true;
    }

    public async Task<BugReportKeyPrincipal?> ValidateAsync(string plaintextKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(plaintextKey)
            || plaintextKey.Length > 128
            || !plaintextKey.StartsWith(BugReportConstants.KeyPrefix, StringComparison.Ordinal))
            return null;

        var key = await repo.FindActiveByHashAsync(
            tokenHashKeys.Hash(TokenHashPurpose.BugReportKey, plaintextKey), ct).ConfigureAwait(false);
        if (key is null)
            return null;

        // A usage trace, throttled so a busy key does not write on every report.
        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (key.LastUsedAt is null || now - key.LastUsedAt.Value >= BugReportConstants.LastUsedThrottle)
        {
            key.LastUsedAt = now;
            await repo.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        return new BugReportKeyPrincipal(key.ProjectId, key.Id);
    }

    private static BugReportKeyDto Map(BugReportKey key) => new()
    {
        Id = key.Id,
        Name = key.Name,
        KeyPrefix = key.KeyPrefix,
        CreatedBy = key.CreatedBy,
        CreatedAt = key.CreatedAt,
        LastUsedAt = key.LastUsedAt,
        RevokedAt = key.RevokedAt
    };
}
