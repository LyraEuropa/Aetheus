// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>The pipelines that read a repository, asked before it is deleted.</summary>
public interface IRepositoryPipelineReader
{
    /// <summary>The names of the pipelines bound to the repository, of those whose definition takes its workspace from it
    /// (<c>source: repository:</c>) and, when it is the project's primary repository, of those bound to none, whether the project, one
    /// of its environments or one of its servers owns them (an imported pipeline excepted). That last group is left out only when git
    /// reads the primary repository and finds no reference in it. A definition that cannot be parsed names nothing.</summary>
    Task<List<string>> GetReadersAsync(int projectId, int repositoryId, string slug, CancellationToken ct = default);
}
