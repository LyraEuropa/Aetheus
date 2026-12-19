// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.BugReports;

/// <summary>The project and key an authenticated ingestion request resolved to.</summary>
public sealed record BugReportKeyPrincipal(int ProjectId, int KeyId);

public interface IBugReportKeyService
{
    /// <summary>Generates a key for a project; null when the project does not exist. The plaintext is in the
    /// answer and nowhere else.</summary>
    Task<CreatedBugReportKeyDto?> CreateAsync(int projectId, CreateBugReportKeyRequest request, string createdBy, CancellationToken ct = default);

    Task<List<BugReportKeyDto>> ListAsync(int projectId, CancellationToken ct = default);

    /// <summary>Revokes a key of that project; false when it is not one of its keys or already revoked.</summary>
    Task<bool> RevokeAsync(int projectId, int keyId, CancellationToken ct = default);

    /// <summary>The project of an active key, or null for an unknown, malformed or revoked one.</summary>
    Task<BugReportKeyPrincipal?> ValidateAsync(string plaintextKey, CancellationToken ct = default);
}
