// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Git;

/// <summary>
/// Fetches the mirror behind a repository of a project, when that repository is the mirror of an
/// external one (its connection is not an Aetheus-hosted one), and stores what the fetch found. Every
/// refresh goes through here: on demand, by the scheduled sweep and before a run.
/// </summary>
public sealed class ExternalMirrorRefresher(
    IGitLightRepository repositories,
    IExternalRepoMirrorService mirror,
    IExternalMirrorGate gate) : IExternalMirrorRefresher
{
    public async Task<string?> RefreshAsync(int projectId, string slug, CancellationToken ct = default)
    {
        var repository = await repositories.FindBySlugAsync(projectId, slug, ct).ConfigureAwait(false);
        return (await RefreshAsync(repository, ct).ConfigureAwait(false)).Error;
    }

    public async Task<ExternalMirrorRefreshResult> RefreshRepositoryAsync(int repositoryId, CancellationToken ct = default)
    {
        var repository = await repositories.FindByIdWithProjectAsync(repositoryId, ct).ConfigureAwait(false);
        return await RefreshAsync(repository, ct).ConfigureAwait(false);
    }

    private async Task<ExternalMirrorRefreshResult> RefreshAsync(GitInternalRepo? repository, CancellationToken ct) =>
        IsMirror(repository)
            ? await gate.RunAsync(repository!.ProjectId, token => FetchAsync(repository.Id, token), ct).ConfigureAwait(false)
            // Not a mirror (the project's own repository, or an unknown repository the caller reports): nothing to fetch.
            : new ExternalMirrorRefreshResult(false, null);

    /// <summary>The row is read again under the gate: the address, and with it the directory, may have changed during the wait,
    /// and a fetch from the former row would bring the former directory back.</summary>
    private async Task<ExternalMirrorRefreshResult> FetchAsync(int repositoryId, CancellationToken ct)
    {
        var repository = await repositories.ReloadWithConnectionAsync(repositoryId, ct).ConfigureAwait(false);
        if (!IsMirror(repository)) return new ExternalMirrorRefreshResult(false, null);

        var connection = repository!.GitConnection!;
        var status = await mirror.SyncAsync(connection, repository, ct).ConfigureAwait(false);
        await repositories.SaveChangesAsync(ct).ConfigureAwait(false);
        return status == GitMirrorStatus.Ready
            ? new ExternalMirrorRefreshResult(true, null)
            : new ExternalMirrorRefreshResult(
                false, string.IsNullOrWhiteSpace(connection.LastFetchError) ? "the remote could not be fetched." : connection.LastFetchError);
    }

    private static bool IsMirror(GitInternalRepo? repository) =>
        repository?.GitConnection is { ProviderType: not GitProviderType.AetheusGit };
}
