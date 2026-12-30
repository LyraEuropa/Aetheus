// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.PackageFeeds;
using Aetheus.Back.Hubs;

namespace Aetheus.Back.Components.Projects;

/// <summary>VER-27: the version of a library project is the latest stable one nuget.org lists for its package. It is
/// read here only (when the package is set, then hourly by <see cref="ProjectNuGetPackageWorker"/>) and stored on the
/// project, which every view reads.</summary>
public sealed class ProjectNuGetPackageService(
    IProjectNuGetPackageRepository repo,
    IPackageVersionResolver registry,
    IAuditService audit,
    IEntityChangeNotifier notifier,
    TimeProvider timeProvider) : IProjectNuGetPackageService
{
    public async Task<bool> SetPackageAsync(int projectId, string? packageId, CancellationToken ct = default)
    {
        var project = await repo.GetAsync(projectId, ct).ConfigureAwait(false);
        if (project is null) return false;
        if (project.DeletionStartedAt is not null || project.DeletionRequestedAt is not null)
            throw new ConflictException("This project is being deleted and can no longer be changed.");

        var wanted = string.IsNullOrWhiteSpace(packageId) ? null : packageId.Trim();
        if (!string.Equals(project.NuGetPackageId, wanted, StringComparison.Ordinal))
        {
            // What was read about another package says nothing of this one.
            await repo.ChangePackageAsync(project.Id, wanted, timeProvider.GetUtcNow().UtcDateTime, ct).ConfigureAwait(false);
            await audit.LogAsync("SetNuGetPackage", "Project", project.Id, $"{project.Name} | {wanted}", ct).ConfigureAwait(false);
        }

        if (wanted is not null)
            await ReadAsync(project.Id, wanted, ct).ConfigureAwait(false);
        await notifier.BroadcastAsync(ResourceType.Project, project.Id, EntityChangeOps.Updated, ct, organizationId: project.OrganizationId).ConfigureAwait(false);
        return true;
    }

    public async Task RefreshAllAsync(CancellationToken ct = default)
    {
        foreach (var published in await repo.GetPublishingProjectsAsync(ct).ConfigureAwait(false))
            await ReadAsync(published.ProjectId, published.PackageId, ct).ConfigureAwait(false);
    }

    /// <summary>Reads nuget.org, then stores the answer only if the project still names <paramref name="packageId"/>: the
    /// package may be changed during the reading, and the request that changed it reads the new one itself.</summary>
    private async Task ReadAsync(int projectId, string packageId, CancellationToken ct)
    {
        var result = await registry.ResolveLatestListedNuGetAsync(packageId, ct).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await (result.Outcome switch
        {
            PackageResolveOutcome.Resolved when result.LatestVersion is { Length: > 0 and <= ProjectNuGetPackageLimits.VersionMaxLength } version =>
                repo.StoreReadingAsync(projectId, packageId, version, NuGetVersionState.Published, now, ct),
            PackageResolveOutcome.Resolved or PackageResolveOutcome.NotFound =>
                repo.StoreReadingAsync(projectId, packageId, null, NuGetVersionState.NotPublished, now, ct),
            _ => repo.MarkUnreachableAsync(projectId, packageId, ct)
        }).ConfigureAwait(false);
    }
}
