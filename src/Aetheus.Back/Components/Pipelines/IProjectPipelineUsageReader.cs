// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>What the pipelines of a project hold on its repositories, for a caller about to change one of them. The pipelines
/// owned by one of the project's environments or servers count as the project's.</summary>
public interface IProjectPipelineUsageReader
{
    /// <summary>The pipelines that name their workspace's repository, as the definition that would run says it: the project's
    /// repository first, the stored one otherwise. A definition that cannot be read cannot run and is left out.</summary>
    Task<List<PipelineNamedSource>> GetNamedSourcesAsync(int projectId, CancellationToken ct = default);

    /// <summary>Whether a run of the project is queued, running or waiting to go on.</summary>
    Task<bool> HasUnfinishedRunAsync(int projectId, CancellationToken ct = default);
}
