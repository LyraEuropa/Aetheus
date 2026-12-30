// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.Components.Projects;

public sealed class ProjectNuGetPackageRepository(AppDbContext db) : IProjectNuGetPackageRepository
{
    public Task<Project?> GetAsync(int projectId, CancellationToken ct = default) =>
        db.Projects.AsNoTracking().FirstOrDefaultAsync(project => project.Id == projectId, ct);

    public Task<List<PublishedProjectPackage>> GetPublishingProjectsAsync(CancellationToken ct = default) =>
        db.Projects.AsNoTracking()
            .Where(project => project.NuGetPackageId != null
                && project.DeletionRequestedAt == null && project.DeletionStartedAt == null)
            .OrderBy(project => project.Id)
            .Select(project => new PublishedProjectPackage(project.Id, project.NuGetPackageId!))
            .ToListAsync(ct);

    public async Task ChangePackageAsync(int projectId, string? packageId, DateTime at, CancellationToken ct = default)
    {
        var rows = db.Projects.Where(project => project.Id == projectId);
        if (db.Database.IsRelational())
            await rows.ExecuteUpdateAsync(set => set
                .SetProperty(project => project.NuGetPackageId, packageId)
                .SetProperty(project => project.NuGetVersion, (string?)null)
                .SetProperty(project => project.NuGetVersionCheckedAt, (DateTime?)null)
                .SetProperty(project => project.NuGetVersionState, NuGetVersionState.NotChecked)
                .SetProperty(project => project.UpdatedAt, at), ct).ConfigureAwait(false);
        else
            await ChangeTrackedAsync(rows, project =>
            {
                project.NuGetPackageId = packageId;
                project.NuGetVersion = null;
                project.NuGetVersionCheckedAt = null;
                project.NuGetVersionState = NuGetVersionState.NotChecked;
            }, ct).ConfigureAwait(false);
    }

    public async Task StoreReadingAsync(
        int projectId, string packageId, string? version, NuGetVersionState state, DateTime at, CancellationToken ct = default)
    {
        var rows = StillNaming(projectId, packageId);
        if (db.Database.IsRelational())
            await rows.ExecuteUpdateAsync(set => set
                .SetProperty(project => project.NuGetVersion, version)
                .SetProperty(project => project.NuGetVersionState, state)
                .SetProperty(project => project.NuGetVersionCheckedAt, at), ct).ConfigureAwait(false);
        else
            await ChangeTrackedAsync(rows, project =>
            {
                project.NuGetVersion = version;
                project.NuGetVersionState = state;
                project.NuGetVersionCheckedAt = at;
            }, ct).ConfigureAwait(false);
    }

    public async Task MarkUnreachableAsync(int projectId, string packageId, CancellationToken ct = default)
    {
        var rows = StillNaming(projectId, packageId);
        if (db.Database.IsRelational())
            await rows.ExecuteUpdateAsync(
                set => set.SetProperty(project => project.NuGetVersionState, NuGetVersionState.Unreachable), ct).ConfigureAwait(false);
        else
            await ChangeTrackedAsync(rows, project => project.NuGetVersionState = NuGetVersionState.Unreachable, ct).ConfigureAwait(false);
    }

    private IQueryable<Project> StillNaming(int projectId, string packageId) =>
        db.Projects.Where(project => project.Id == projectId && project.NuGetPackageId == packageId);

    /// <summary>InMemory (unit tests) has no set-based update.</summary>
    private async Task ChangeTrackedAsync(IQueryable<Project> rows, Action<Project> change, CancellationToken ct)
    {
        if (await rows.FirstOrDefaultAsync(ct).ConfigureAwait(false) is not { } project) return;
        change(project);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
