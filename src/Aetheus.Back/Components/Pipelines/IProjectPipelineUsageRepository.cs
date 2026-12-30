// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

public interface IProjectPipelineUsageRepository
{
    Task<List<PipelineUsageRow>> GetPipelinesAsync(int projectId, CancellationToken ct = default);

    /// <summary>The names of the pipelines whose source repository is this one.</summary>
    Task<List<string>> GetNamesBoundToRepositoryAsync(int repositoryId, CancellationToken ct = default);

    Task<bool> HasUnfinishedRunAsync(int projectId, CancellationToken ct = default);
}
