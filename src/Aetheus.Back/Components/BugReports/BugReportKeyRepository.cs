// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.BugReports;

internal sealed class BugReportKeyRepository(AppDbContext db) : IBugReportKeyRepository
{
    public void Add(BugReportKey key) => db.BugReportKeys.Add(key);

    public Task<bool> ProjectExistsAsync(int projectId, CancellationToken ct = default) =>
        db.Projects.AnyAsync(project => project.Id == projectId, ct);

    public Task<BugReportKey?> FindActiveByHashAsync(string hash, CancellationToken ct = default) =>
        db.BugReportKeys.FirstOrDefaultAsync(key => key.KeyHash == hash && key.RevokedAt == null, ct);

    public Task<List<BugReportKey>> GetForProjectAsync(int projectId, CancellationToken ct = default) =>
        db.BugReportKeys.AsNoTracking()
            .Where(key => key.ProjectId == projectId)
            .OrderByDescending(key => key.CreatedAt).ThenBy(key => key.Id)
            .ToListAsync(ct);

    public Task<BugReportKey?> FindForProjectAsync(int projectId, int keyId, CancellationToken ct = default) =>
        db.BugReportKeys.FirstOrDefaultAsync(key => key.ProjectId == projectId && key.Id == keyId, ct);

    public Task SaveChangesAsync(CancellationToken ct = default) => db.SaveChangesAsync(ct);
}
