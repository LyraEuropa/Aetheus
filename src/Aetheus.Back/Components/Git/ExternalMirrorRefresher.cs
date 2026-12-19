// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Git;

/// <summary>
/// Fetches the mirror behind a repository of a project, when that repository is the mirror of an
/// external one (its connection is not an Aetheus-hosted one).
/// </summary>
public sealed class ExternalMirrorRefresher(
    IGitLightRepository repositories,
    IExternalRepoMirrorService mirror) : IExternalMirrorRefresher
{
    public async Task<string?> RefreshAsync(int projectId, string slug, CancellationToken ct = default)
    {
        var repository = await repositories.FindBySlugAsync(projectId, slug, ct).ConfigureAwait(false);
        return (await FetchAsync(repository, ct).ConfigureAwait(false)).Error;
    }

    public async Task<ExternalMirrorRefreshResult> RefreshRepositoryAsync(int repositoryId, CancellationToken ct = default)
    {
        var repository = await repositories.FindByIdWithProjectAsync(repositoryId, ct).ConfigureAwait(false);
        return await FetchAsync(repository, ct).ConfigureAwait(false);
    }

    private async Task<ExternalMirrorRefreshResult> FetchAsync(GitInternalRepo? repository, CancellationToken ct)
    {
        if (repository?.GitConnection is not { ProviderType: not GitProviderType.AetheusGit } connection)
        {
            // Not a mirror (the project's own repository, or an unknown repository the caller reports): nothing to fetch.
            return new ExternalMirrorRefreshResult(false, null);
        }

        var status = await mirror.SyncAsync(connection, repository, ct).ConfigureAwait(false);
        await repositories.SaveChangesAsync(ct).ConfigureAwait(false);
        return status == GitMirrorStatus.Ready
            ? new ExternalMirrorRefreshResult(true, null)
            : new ExternalMirrorRefreshResult(
                false, string.IsNullOrWhiteSpace(connection.LastFetchError) ? "the remote could not be fetched." : connection.LastFetchError);
    }
}
