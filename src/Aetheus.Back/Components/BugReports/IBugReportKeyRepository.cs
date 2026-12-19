// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.BugReports;

public interface IBugReportKeyRepository
{
    void Add(BugReportKey key);

    Task<bool> ProjectExistsAsync(int projectId, CancellationToken ct = default);

    /// <summary>The key with this hash when it exists and is not revoked (tracked, so its last use can be stamped).</summary>
    Task<BugReportKey?> FindActiveByHashAsync(string hash, CancellationToken ct = default);

    Task<List<BugReportKey>> GetForProjectAsync(int projectId, CancellationToken ct = default);

    /// <summary>A key of that project (tracked); null when it belongs to another project.</summary>
    Task<BugReportKey?> FindForProjectAsync(int projectId, int keyId, CancellationToken ct = default);

    Task SaveChangesAsync(CancellationToken ct = default);
}
