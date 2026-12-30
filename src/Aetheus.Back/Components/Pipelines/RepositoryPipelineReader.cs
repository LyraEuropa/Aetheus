// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Git;

namespace Aetheus.Back.Components.Pipelines;

internal sealed class RepositoryPipelineReader(
    IProjectPipelineUsageRepository usage,
    IProjectPipelineUsageReader named,
    IGitLightService git,
    IGitLightCliService cli) : IRepositoryPipelineReader
{
    public async Task<List<string>> GetReadersAsync(int projectId, int repositoryId, string slug, CancellationToken ct = default)
    {
        var readers = await usage.GetNamesBoundToRepositoryAsync(repositoryId, ct).ConfigureAwait(false);
        readers.AddRange((await named.GetNamedSourcesAsync(projectId, ct).ConfigureAwait(false))
            .Where(source => string.Equals(source.Repository, slug, StringComparison.OrdinalIgnoreCase))
            .Select(source => source.Pipeline));

        // An empty repository gives nothing to the pipelines that name none: deleting it is how a project then takes an external one.
        // The database's flag is late on a push, and may stay so after a crash: the disk is asked before it is believed.
        var primary = ProjectPrimaryRepository.Select(await git.GetAccessibleRepositoriesAsync([projectId], ct).ConfigureAwait(false));
        if (primary?.Id == repositoryId
            && !(primary.IsEmpty && await cli.HoldsNoRefAsync(git.ResolveDiskPath(projectId, slug), ct).ConfigureAwait(false)))
            readers.AddRange((await usage.GetPipelinesAsync(projectId, ct).ConfigureAwait(false))
                .Where(pipeline => pipeline is { BuildsRepository: true, SourceRepositoryId: null })
                .Select(pipeline => pipeline.Name));
        return [.. readers.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }
}
